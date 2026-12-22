using System.Diagnostics;
using System.Runtime.InteropServices;
using Keytile.App.Models;
using Keytile.App.Native;

namespace Keytile.App.Services;

public sealed record CapturedWindowInfo(
    nint Hwnd,
    string ProcessName,
    string Title,
    PixelRect VisibleBounds,
    MonitorSnapshot Monitor)
{
    public string MenuLabel
    {
        get
        {
            string shortTitle = Title.Length > 34 ? Title[..34] + "…" : Title;
            string header = string.IsNullOrWhiteSpace(shortTitle)
                ? ProcessName
                : (string.Equals(ProcessName, shortTitle, StringComparison.OrdinalIgnoreCase)
                    ? shortTitle
                    : $"{ProcessName} — {shortTitle}");
            return $"{header}  ({VisibleBounds.Width}×{VisibleBounds.Height})";
        }
    }
}

public sealed record RunningAppInfo(
    string ProcessName,
    string DisplayTitle)
{
    public string MenuLabel =>
        string.IsNullOrWhiteSpace(DisplayTitle) ||
        string.Equals(ProcessName, DisplayTitle, StringComparison.OrdinalIgnoreCase)
            ? ProcessName
            : $"{ProcessName} — {(DisplayTitle.Length > 28 ? DisplayTitle[..28] + "…" : DisplayTitle)}";
}

/// <summary>
/// Enumerates visible, non-minimized manageable external windows in Win32 Z-order
/// (most-recently-active external window first) and converts a selected window's visible
/// DWM bounds into a CustomZone. Never logs window titles to disk.
/// </summary>
public sealed class WindowCaptureService
{
    private readonly IMonitorService _monitors;
    private readonly IWindowFilterService _filter;
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    public WindowCaptureService(IMonitorService monitors, IWindowFilterService filter)
    {
        _monitors = monitors;
        _filter = filter;
    }

    public IReadOnlyList<CapturedWindowInfo> GetCapturableWindows(int maxCount = 14)
    {
        var allMonitors = _monitors.GetAllMonitors();
        var results = new List<CapturedWindowInfo>();

        NativeMethods.EnumWindows((hwnd, lParam) =>
        {
            if (results.Count >= maxCount)
                return false;

            if (NativeMethods.IsIconic(hwnd))
                return true;

            // Never list Keytile's own windows in capture menu
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == _ownPid)
                return true;

            if (!_filter.IsManageableWindowIgnoringExclusions(hwnd))
                return true;

            if (!TryGetVisibleBounds(hwnd, out var bounds) || bounds.Width < 80 || bounds.Height < 80)
                return true;

            var mon = _monitors.FromWindow(hwnd);
            if (mon is null)
                return true;

            var matchedMon = allMonitors.FirstOrDefault(m => m.Handle == mon.Handle) ?? mon;

            string title = ReadWindowTitle(hwnd);
            string procName = ReadProcessName(hwnd);
            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(procName))
                return true;

            results.Add(new CapturedWindowInfo(hwnd, procName, title, bounds, matchedMon));
            return true;
        }, 0);

        return results;
    }

    /// <summary>
    /// Enumerates ALL running external windowed applications WITHOUT applying ExcludedProcessNames filtering,
    /// including minimized or non-resizable apps, so the blacklist search/picker always finds running programs.
    /// </summary>
    public IReadOnlyList<RunningAppInfo> GetRunningExternalApps(string? searchQuery = null, int maxCount = 24)
    {
        var seen = new Dictionary<string, RunningAppInfo>(StringComparer.OrdinalIgnoreCase);

        NativeMethods.EnumWindows((hwnd, lParam) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
                return true;

            if (NativeMethods.GetAncestor(hwnd, NativeConstants.GA_ROOT) != hwnd)
                return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == _ownPid)
                return true;

            string title = ReadWindowTitle(hwnd);
            if (string.IsNullOrWhiteSpace(title))
                return true;

            string procName = ConfigValidator.NormalizeProcessName(ReadProcessName(hwnd));
            if (string.IsNullOrEmpty(procName) ||
                string.Equals(procName, "TextInputHost", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(procName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(title))
            {
                return true;
            }

            if (!seen.ContainsKey(procName))
                seen[procName] = new RunningAppInfo(procName, title);

            return true;
        }, 0);

        IEnumerable<RunningAppInfo> list = seen.Values;
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            string q = searchQuery.Trim();
            list = list.Where(a =>
                a.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                a.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        return list
            .OrderBy(a => a.ProcessName, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToList();
    }

    public static CustomZone CreateZoneFromWindow(
        CapturedWindowInfo info,
        ZoneUnit unit,
        int order)
    {
        var coords = LayoutMath.PixelRectToZoneCoordinates(info.VisibleBounds, info.Monitor, unit);
        string rawName = string.IsNullOrWhiteSpace(info.ProcessName)
            ? "캡처한 영역"
            : $"{info.ProcessName} 영역";
        if (rawName.Length > 36)
            rawName = rawName[..36];

        return new CustomZone
        {
            Id = $"zone-{Guid.NewGuid():N}"[..17],
            Name = rawName,
            Order = order,
            Unit = unit,
            X = coords.X,
            Y = coords.Y,
            Width = coords.Width,
            Height = coords.Height,
            EnableDragSnap = true,
            AccentColor = CustomZone.DefaultAccentColor,
            Hotkey = null
        };
    }

    private static bool TryGetVisibleBounds(nint hwnd, out PixelRect rect)
    {
        int hr = NativeMethods.DwmGetWindowAttribute(
            hwnd,
            NativeConstants.DWMWA_EXTENDED_FRAME_BOUNDS,
            out RECT ext,
            Marshal.SizeOf<RECT>());
        if (hr == 0)
        {
            rect = ext.ToPixelRect();
            if (!rect.IsEmpty)
                return true;
        }

        if (NativeMethods.GetWindowRect(hwnd, out RECT win))
        {
            rect = win.ToPixelRect();
            return !rect.IsEmpty;
        }

        rect = PixelRect.Empty;
        return false;
    }

    private static string ReadWindowTitle(nint hwnd)
    {
        int len = NativeMethods.GetWindowTextLengthW(hwnd);
        if (len <= 0) return string.Empty;
        var buf = new char[Math.Min(len + 1, 256)];
        int read = NativeMethods.GetWindowTextW(hwnd, buf, buf.Length);
        return read > 0 ? new string(buf, 0, read).Trim() : string.Empty;
    }

    private static string ReadProcessName(nint hwnd)
    {
        try
        {
            _ = NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return string.Empty;
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }
}
