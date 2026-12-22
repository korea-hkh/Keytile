using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Keytile.App.Native;
using Microsoft.Win32;

namespace Keytile.App.Services;

public sealed record AppSearchEntry(
    string ProcessName,
    string DisplayName,
    bool IsRunning,
    string? ExecutablePath = null)
{
    public string SuggestionLabel
    {
        get
        {
            string shortDisplay = DisplayName.Length > 28 ? DisplayName[..28] + "…" : DisplayName;
            string tag = IsRunning ? "실행 중" : "설치됨";
            if (string.IsNullOrWhiteSpace(shortDisplay) ||
                string.Equals(shortDisplay, ProcessName, StringComparison.OrdinalIgnoreCase))
            {
                return $"{ProcessName} ({tag})";
            }
            return $"{shortDisplay} [{ProcessName}] · {tag}";
        }
    }
}

/// <summary>
/// Discovers installed Windows applications (Registry App Paths, Uninstall, Start Menu .lnk,
/// WindowsApps, and live running external processes) with Hangul Choseong (초성) search
/// and native Win32 SHGetFileInfoW icon extraction.
/// </summary>
public sealed class InstalledAppSearchService
{
    private static readonly char[] HangulChoseong =
    [
        'ㄱ', 'ㄲ', 'ㄴ', 'ㄷ', 'ㄸ', 'ㄹ', 'ㅁ', 'ㅂ', 'ㅃ',
        'ㅅ', 'ㅆ', 'ㅇ', 'ㅈ', 'ㅉ', 'ㅊ', 'ㅋ', 'ㅌ', 'ㅍ', 'ㅎ'
    ];

    private readonly WindowCaptureService _windowCapture;
    private readonly object _cacheSync = new();
    private List<AppSearchEntry>? _installedCache;
    private Task? _warmupTask;

    public InstalledAppSearchService(WindowCaptureService windowCapture)
    {
        _windowCapture = windowCapture;
    }

    public void WarmUpAsync()
    {
        lock (_cacheSync)
        {
            if (_installedCache is not null || _warmupTask is not null)
                return;
            _warmupTask = Task.Run(BuildInstalledCache);
        }
    }

    public void InvalidateCache()
    {
        lock (_cacheSync)
        {
            _installedCache = null;
            _warmupTask = null;
        }
    }

    public IReadOnlyList<AppSearchEntry> GetAllApps(bool forceRefresh = false)
    {
        if (forceRefresh)
            InvalidateCache();

        return Search(query: null, maxResults: 500);
    }

    public AppSearchEntry? FindByProcessName(string processName)
    {
        string norm = ConfigValidator.NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(norm))
            return null;

        var cached = GetInstalledAppsSnapshot();
        var hit = cached.FirstOrDefault(a => string.Equals(a.ProcessName, norm, StringComparison.OrdinalIgnoreCase));
        if (hit is not null)
            return hit;

        string? runningExe = TryGetRunningExePath(norm);
        return runningExe is not null
            ? new AppSearchEntry(norm, norm, true, runningExe)
            : null;
    }

    public IReadOnlyList<AppSearchEntry> Search(string? query, int maxResults = 16)
    {
        var running = _windowCapture.GetRunningExternalApps(maxCount: 60);
        var installed = GetInstalledAppsSnapshot();

        var merged = new Dictionary<string, AppSearchEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var app in installed)
        {
            merged[app.ProcessName] = app;
        }

        foreach (var run in running)
        {
            string proc = ConfigValidator.NormalizeProcessName(run.ProcessName);
            if (string.IsNullOrEmpty(proc)) continue;

            string? exePath = TryGetRunningExePath(proc);

            if (merged.TryGetValue(proc, out var existing))
            {
                string bestName = !string.IsNullOrWhiteSpace(existing.DisplayName) ? existing.DisplayName : run.DisplayTitle;
                merged[proc] = new AppSearchEntry(proc, bestName, IsRunning: true, existing.ExecutablePath ?? exePath);
            }
            else
            {
                merged[proc] = new AppSearchEntry(proc, run.DisplayTitle, IsRunning: true, exePath);
            }
        }

        IEnumerable<AppSearchEntry> items = merged.Values;
        if (!string.IsNullOrWhiteSpace(query))
        {
            string q = query.Trim();
            items = items.Where(a => MatchesQuery(a, q));

            return items
                .OrderByDescending(a => a.DisplayName.StartsWith(q, StringComparison.OrdinalIgnoreCase) ||
                                        a.ProcessName.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(a => a.IsRunning)
                .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Take(maxResults)
                .ToList();
        }

        return items
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(maxResults)
            .ToList();
    }

    /// <summary>
    /// Matches normal substring (English/Korean) OR Hangul Choseong (초성) sequence (e.g., "ㄱㅅㄱ" -> "계산기", "ㅋㅌ" -> "카카오톡").
    /// </summary>
    public static bool MatchesQuery(AppSearchEntry entry, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        string q = query.Trim();
        if (entry.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            entry.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (IsChoseongQuery(q))
        {
            string initials = ExtractChoseong(entry.DisplayName);
            if (initials.Contains(q, StringComparison.Ordinal))
                return true;

            // Also match ignoring spaces (e.g., "ㅋㄹ" -> "구글 크롬" -> "ㄱㄱㅋㄹ")
            string compactInitials = ExtractChoseong(entry.DisplayName.Replace(" ", ""));
            if (compactInitials.Contains(q, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static bool IsChoseongQuery(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        foreach (char c in query)
        {
            if (c == ' ') continue;
            if (c < 'ㄱ' || c > 'ㅎ')
                return false;
        }
        return true;
    }

    public static string ExtractChoseong(string text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        foreach (char ch in text)
        {
            if (ch >= 0xAC00 && ch <= 0xD7A3)
            {
                int index = (ch - 0xAC00) / (21 * 28);
                sb.Append(HangulChoseong[index]);
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Extracts a frozen WPF BitmapSource icon for an executable via Win32 SHGetFileInfoW (zero System.Drawing).
    /// </summary>
    public static ImageSource? TryExtractAppIcon(string? executablePath)
    {
        string target = !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath)
            ? executablePath
            : "app.exe";
        uint flags = NativeConstants.SHGFI_ICON | NativeConstants.SHGFI_LARGEICON;
        if (!File.Exists(target))
            flags |= NativeConstants.SHGFI_USEFILEATTRIBUTES;

        nint res = NativeMethods.SHGetFileInfoW(
            target,
            NativeConstants.FILE_ATTRIBUTE_NORMAL,
            out SHFILEINFOW shfi,
            (uint)Marshal.SizeOf<SHFILEINFOW>(),
            flags);

        if (res == 0 || shfi.hIcon == 0)
            return null;

        try
        {
            var src = Imaging.CreateBitmapSourceFromHIcon(
                shfi.hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromWidthAndHeight(24, 24));
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeMethods.DestroyIcon(shfi.hIcon);
        }
    }

    /// <summary>
    /// Extracts a normalized process name (without .exe) from a Windows path, quoted command,
    /// or Registry DisplayIcon value (e.g., `"C:\App\KakaoTalk.exe",0`).
    /// </summary>
    public static string ExtractExeProcessName(string? rawValue)
    {
        string path = ExtractExePath(rawValue);
        if (string.IsNullOrEmpty(path))
            return string.Empty;

        try
        {
            return ConfigValidator.NormalizeProcessName(Path.GetFileNameWithoutExtension(path));
        }
        catch
        {
            return string.Empty;
        }
    }

    public static string ExtractExePath(string? rawValue)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return string.Empty;

        string s = rawValue.Trim();
        int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx < 0)
            return string.Empty;

        string upToExe = s[..(exeIdx + 4)].Trim().Trim('"', '\'');
        int lastQuote = upToExe.LastIndexOf('"');
        if (lastQuote >= 0)
            upToExe = upToExe[(lastQuote + 1)..];

        return Environment.ExpandEnvironmentVariables(upToExe.Trim());
    }

    private IReadOnlyList<AppSearchEntry> GetInstalledAppsSnapshot()
    {
        lock (_cacheSync)
        {
            if (_installedCache is not null)
                return _installedCache;
        }

        return BuildInstalledCache();
    }

    private List<AppSearchEntry> BuildInstalledCache()
    {
        var map = new Dictionary<string, AppSearchEntry>(StringComparer.OrdinalIgnoreCase);

        ScanAppPaths(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", map);
        ScanAppPaths(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", map);

        ScanUninstallKey(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", map);
        ScanUninstallKey(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall", map);
        ScanUninstallKey(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", map);

        ScanStartMenuShortcuts(map);
        ScanCommonBuiltInApps(map);

        var filtered = map.Values
            .Where(a => !IsNoiseExecutable(a.ProcessName))
            .OrderBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        lock (_cacheSync)
        {
            _installedCache = filtered;
        }

        return filtered;
    }

    private static void ScanAppPaths(RegistryKey root, string subKeyPath, Dictionary<string, AppSearchEntry> map)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath, writable: false);
            if (key is null) return;

            foreach (string subName in key.GetSubKeyNames())
            {
                string proc = ExtractExeProcessName(subName);
                if (string.IsNullOrEmpty(proc)) continue;

                string displayName = proc;
                string? exePath = null;
                try
                {
                    using var sub = key.OpenSubKey(subName, writable: false);
                    string? rawPath = sub?.GetValue(null) as string;
                    string candidate = ExtractExePath(rawPath);
                    if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                    {
                        exePath = candidate;
                        var fvi = FileVersionInfo.GetVersionInfo(candidate);
                        if (!string.IsNullOrWhiteSpace(fvi.FileDescription))
                            displayName = fvi.FileDescription.Trim();
                        else if (!string.IsNullOrWhiteSpace(fvi.ProductName))
                            displayName = fvi.ProductName.Trim();
                    }
                }
                catch { }

                UpsertEntry(map, proc, displayName, exePath);
            }
        }
        catch { }
    }

    private static void ScanUninstallKey(RegistryKey root, string subKeyPath, Dictionary<string, AppSearchEntry> map)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath, writable: false);
            if (key is null) return;

            foreach (string subName in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(subName, writable: false);
                    if (sub is null) continue;

                    string? displayName = sub.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(displayName)) continue;

                    string exePath = ExtractExePath(sub.GetValue("DisplayIcon") as string);
                    string proc = ExtractExeProcessName(exePath);
                    if (string.IsNullOrEmpty(proc) || IsNoiseExecutable(proc))
                        continue;

                    UpsertEntry(map, proc, displayName.Trim(), File.Exists(exePath) ? exePath : null);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void ScanStartMenuShortcuts(Dictionary<string, AppSearchEntry> map)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) return;

        dynamic? shell;
        try { shell = Activator.CreateInstance(shellType); }
        catch { return; }
        if (shell is null) return;

        string[] roots =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs")
        ];

        foreach (string dir in roots)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string lnkPath in Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories))
                {
                    try
                    {
                        string lnkName = Path.GetFileNameWithoutExtension(lnkPath);
                        if (string.IsNullOrWhiteSpace(lnkName) ||
                            lnkName.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                            lnkName.Contains("제거", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        dynamic shortcut = shell.CreateShortcut(lnkPath);
                        string? targetPath = shortcut.TargetPath as string;
                        string exePath = ExtractExePath(targetPath);
                        string proc = ExtractExeProcessName(exePath);
                        if (string.IsNullOrEmpty(proc) || IsNoiseExecutable(proc))
                            continue;

                        UpsertEntry(map, proc, lnkName.Trim(), File.Exists(exePath) ? exePath : null);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private static void ScanCommonBuiltInApps(Dictionary<string, AppSearchEntry> map)
    {
        string sys32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
        string winApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps");

        (string Proc, string Display, string Path)[] builtIns =
        [
            ("notepad", "메모장 (Notepad)", Path.Combine(sys32, "notepad.exe")),
            ("mspaint", "그림판 (Paint)", Path.Combine(sys32, "mspaint.exe")),
            ("CalculatorApp", "계산기 (Calculator)", Path.Combine(sys32, "calc.exe")),
            ("mstsc", "원격 데스크톱 연결 (mstsc)", Path.Combine(sys32, "mstsc.exe")),
            ("Taskmgr", "작업 관리자 (Task Manager)", Path.Combine(sys32, "Taskmgr.exe")),
            ("WindowsTerminal", "Windows 터미널 (Terminal)", Path.Combine(winApps, "wt.exe")),
            ("SnippingTool", "캡처 도구 (Snipping Tool)", Path.Combine(sys32, "SnippingTool.exe")),
            ("explorer", "파일 탐색기 (Explorer)", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        ];

        foreach (var (proc, display, path) in builtIns)
        {
            string? validPath = File.Exists(path) ? path : null;
            if (!map.ContainsKey(proc))
                map[proc] = new AppSearchEntry(proc, display, IsRunning: false, validPath);
        }
    }

    private static void UpsertEntry(Dictionary<string, AppSearchEntry> map, string proc, string displayName, string? exePath)
    {
        if (!map.TryGetValue(proc, out var existing))
        {
            map[proc] = new AppSearchEntry(proc, displayName, IsRunning: false, exePath);
            return;
        }

        string bestName = string.Equals(existing.DisplayName, proc, StringComparison.OrdinalIgnoreCase) &&
                          !string.Equals(displayName, proc, StringComparison.OrdinalIgnoreCase)
            ? displayName
            : existing.DisplayName;
        string? bestPath = existing.ExecutablePath ?? exePath;
        map[proc] = new AppSearchEntry(proc, bestName, existing.IsRunning, bestPath);
    }

    private static string? TryGetRunningExePath(string procName)
    {
        try
        {
            var procs = Process.GetProcessesByName(procName);
            foreach (var p in procs)
            {
                try
                {
                    string? path = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                        return path;
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return null;
    }

    private static bool IsNoiseExecutable(string proc)
    {
        if (string.IsNullOrWhiteSpace(proc)) return true;
        return proc.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
               proc.Contains("uninstall", StringComparison.OrdinalIgnoreCase) ||
               proc.Equals("msiexec", StringComparison.OrdinalIgnoreCase) ||
               proc.Equals("rundll32", StringComparison.OrdinalIgnoreCase) ||
               proc.Equals("cmd", StringComparison.OrdinalIgnoreCase) ||
               proc.Equals("Keytile", StringComparison.OrdinalIgnoreCase);
    }
}
