using System.IO;
using System.Text;
using System.Text.Json;
using Keytile.App.Models;

namespace Keytile.App.Services;

public enum KeytileHotkeyOwnerKind
{
    SplitPreset,
    UtilityAction,
    CustomZone,
    LayoutSwitch
}

public sealed record WinHotKeyExternalEntry(
    string Name,
    string DisplayName,
    string? ItemType,
    HotkeyBinding Hotkey,
    string Signature);

public sealed record WinHotKeyConflictItem(
    HotkeyBinding Hotkey,
    string Signature,
    KeytileHotkeyOwnerKind OwnerKind,
    string OwnerKey,
    string KeytileLabel,
    string WinHotKeyItemName,
    string WinHotKeyDisplayName,
    string? WinHotKeyItemType)
{
    public int SuggestedTabIndex => OwnerKind is KeytileHotkeyOwnerKind.SplitPreset or KeytileHotkeyOwnerKind.UtilityAction ? 0 : 1;
}

public sealed record WinHotKeyScanResult(
    bool IsConfigFound,
    string? ConfigPath,
    int ActiveExternalItemCount,
    IReadOnlyList<WinHotKeyConflictItem> Conflicts,
    IReadOnlyDictionary<string, WinHotKeyExternalEntry> ExternalEntriesBySignature)
{
    public static WinHotKeyScanResult Empty { get; } = new(
        false,
        null,
        0,
        [],
        new Dictionary<string, WinHotKeyExternalEntry>(StringComparer.Ordinal));

    public bool HasConflicts => Conflicts.Count > 0;

    public string ConflictFingerprint => Conflicts.Count == 0
        ? string.Empty
        : string.Join("|", Conflicts
            .Select(c => $"{c.Signature}:{c.OwnerKind}:{c.OwnerKey}:{c.WinHotKeyItemName}")
            .OrderBy(s => s, StringComparer.Ordinal));

    public WinHotKeyExternalEntry? FindExternalMatch(HotkeyBinding? binding)
    {
        if (binding is null || ExternalEntriesBySignature.Count == 0)
            return null;
        return ExternalEntriesBySignature.TryGetValue(binding.GetCanonicalSignature(), out var entry)
            ? entry
            : null;
    }
}

public interface IWinHotKeyEnvironment
{
    IReadOnlyList<string> GetCandidateConfigPaths();
    bool FileExists(string path);
    DateTime GetLastWriteTimeUtc(string path);
    string ReadAllTextShared(string path);
}

public sealed class SystemWinHotKeyEnvironment : IWinHotKeyEnvironment
{
    private readonly string _appData;
    private readonly string _localAppData;

    public SystemWinHotKeyEnvironment(string? appData = null, string? localAppData = null)
    {
        _appData = appData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _localAppData = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    public IReadOnlyList<string> GetCandidateConfigPaths()
    {
        var paths = new List<string>(4);

        if (!string.IsNullOrWhiteSpace(_appData))
            paths.Add(Path.Combine(_appData, "WinHotKey", "config.json"));

        // Also check MSIX virtualized Roaming AppData if installed via Store/MSIX
        try
        {
            string packagesDir = Path.Combine(_localAppData, "Packages");
            if (Directory.Exists(packagesDir))
            {
                foreach (string pkgDir in Directory.EnumerateDirectories(packagesDir, "*WinHotKey*"))
                {
                    paths.Add(Path.Combine(pkgDir, "LocalCache", "Roaming", "WinHotKey", "config.json"));
                }
            }
        }
        catch
        {
            // Ignore unauthorized or missing package folders.
        }

        return paths;
    }

    public bool FileExists(string path) => File.Exists(path);

    public DateTime GetLastWriteTimeUtc(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    public string ReadAllTextShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// Read-only detector that inspects WinHotKey's config.json (%AppData%\WinHotKey\config.json or MSIX roaming path)
/// to find exact shortcut collisions with Keytile regardless of whether WinHotKey is currently running.
/// </summary>
public sealed class WinHotKeyConflictDetector
{
    private readonly IWinHotKeyEnvironment _env;

    public WinHotKeyConflictDetector(IWinHotKeyEnvironment? env = null)
    {
        _env = env ?? new SystemWinHotKeyEnvironment();
    }

    public WinHotKeyScanResult Detect(AppConfig config)
    {
        string? configPath = ResolveBestConfigPath();
        if (configPath is null)
            return WinHotKeyScanResult.Empty;

        Dictionary<string, WinHotKeyExternalEntry> externalBySig;
        int activeCount;

        try
        {
            string json = _env.ReadAllTextShared(configPath);
            (externalBySig, activeCount) = ParseWinHotKeyConfig(json);
        }
        catch
        {
            return new WinHotKeyScanResult(
                IsConfigFound: true,
                ConfigPath: configPath,
                ActiveExternalItemCount: 0,
                Conflicts: [],
                ExternalEntriesBySignature: new Dictionary<string, WinHotKeyExternalEntry>(StringComparer.Ordinal));
        }

        var conflicts = CrossCheck(config, externalBySig);
        return new WinHotKeyScanResult(
            IsConfigFound: true,
            ConfigPath: configPath,
            ActiveExternalItemCount: activeCount,
            Conflicts: conflicts,
            ExternalEntriesBySignature: externalBySig);
    }

    private string? ResolveBestConfigPath()
    {
        string? best = null;
        DateTime bestTime = DateTime.MinValue;

        foreach (string path in _env.GetCandidateConfigPaths())
        {
            if (!_env.FileExists(path))
                continue;

            var mtime = _env.GetLastWriteTimeUtc(path);
            if (best is null || mtime > bestTime)
            {
                best = path;
                bestTime = mtime;
            }
        }

        return best;
    }

    public static (Dictionary<string, WinHotKeyExternalEntry> BySignature, int ActiveCount) ParseWinHotKeyConfig(string json)
    {
        var bySig = new Dictionary<string, WinHotKeyExternalEntry>(StringComparer.Ordinal);
        int activeCount = 0;

        if (string.IsNullOrWhiteSpace(json))
            return (bySig, 0);

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object ||
            !doc.RootElement.TryGetProperty("items", out var itemsEl) ||
            itemsEl.ValueKind != JsonValueKind.Array)
        {
            return (bySig, 0);
        }

        foreach (var item in itemsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            // Default enabled = true unless explicitly false
            if (item.TryGetProperty("enabled", out var enabledEl) && enabledEl.ValueKind == JsonValueKind.False)
                continue;

            if (!item.TryGetProperty("hotkey", out var hkEl) || hkEl.ValueKind != JsonValueKind.Object)
                continue;

            if (!hkEl.TryGetProperty("virtualKey", out var vkEl) || !vkEl.TryGetInt32(out int vk) || vk <= 0 || vk > 0xFE)
                continue;

            var mods = new List<HotkeyModifier>(3);
            bool usesWinKey = false;
            if (hkEl.TryGetProperty("modifiers", out var modsEl) && modsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var modEl in modsEl.EnumerateArray())
                {
                    if (modEl.ValueKind != JsonValueKind.String)
                        continue;
                    string? raw = modEl.GetString()?.Trim();
                    if (string.IsNullOrEmpty(raw))
                        continue;

                    if (raw.Equals("Control", StringComparison.OrdinalIgnoreCase) ||
                        raw.Equals("Ctrl", StringComparison.OrdinalIgnoreCase))
                    {
                        mods.Add(HotkeyModifier.Control);
                    }
                    else if (raw.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                    {
                        mods.Add(HotkeyModifier.Alt);
                    }
                    else if (raw.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                    {
                        mods.Add(HotkeyModifier.Shift);
                    }
                    else if (raw.Equals("Win", StringComparison.OrdinalIgnoreCase) ||
                             raw.Equals("Windows", StringComparison.OrdinalIgnoreCase))
                    {
                        usesWinKey = true;
                    }
                }
            }

            if (usesWinKey || mods.Count == 0)
                continue;

            string rawName = item.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? (nameEl.GetString() ?? string.Empty).Trim()
                : string.Empty;
            string? itemType = item.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
                ? typeEl.GetString()?.Trim()
                : null;

            if (string.IsNullOrWhiteSpace(rawName))
                rawName = "이름 없는 항목";

            var binding = new HotkeyBinding(mods, vk, HotkeyBinding.FormatVirtualKey(vk));
            string sig = binding.GetCanonicalSignature();
            activeCount++;

            if (!bySig.ContainsKey(sig))
            {
                bySig[sig] = new WinHotKeyExternalEntry(
                    Name: rawName,
                    DisplayName: FormatShortDisplayName(rawName, itemType),
                    ItemType: itemType,
                    Hotkey: binding,
                    Signature: sig);
            }
        }

        return (bySig, activeCount);
    }

    public static IReadOnlyList<WinHotKeyConflictItem> CrossCheck(
        AppConfig config,
        IReadOnlyDictionary<string, WinHotKeyExternalEntry> externalBySig)
    {
        if (externalBySig.Count == 0)
            return [];

        var conflicts = new List<WinHotKeyConflictItem>();
        var activeProfile = config.GetActiveProfile();

        // 1. Active profile's 13 split presets
        foreach (var preset in SplitPresets.All)
        {
            if (activeProfile.SplitHotkeys.TryGetValue(preset.Id, out var binding) &&
                binding is not null &&
                externalBySig.TryGetValue(binding.GetCanonicalSignature(), out var ext))
            {
                conflicts.Add(new WinHotKeyConflictItem(
                    binding, ext.Signature, KeytileHotkeyOwnerKind.SplitPreset,
                    preset.Id.ToString(), $"기본 분할 · {preset.DisplayName}",
                    ext.Name, ext.DisplayName, ext.ItemType));
            }
        }

        // 2. Active profile's 5 utility actions
        foreach (var util in UtilityActions.All)
        {
            if (activeProfile.UtilityHotkeys.TryGetValue(util.Id, out var binding) &&
                binding is not null &&
                externalBySig.TryGetValue(binding.GetCanonicalSignature(), out var ext))
            {
                conflicts.Add(new WinHotKeyConflictItem(
                    binding, ext.Signature, KeytileHotkeyOwnerKind.UtilityAction,
                    util.Id.ToString(), $"유틸리티 · {util.DisplayName}",
                    ext.Name, ext.DisplayName, ext.ItemType));
            }
        }

        // 3. Layout switch hotkeys (all custom layouts + built-in split templates)
        foreach (var layout in config.LayoutSets)
        {
            if (layout.SwitchHotkey is not null &&
                externalBySig.TryGetValue(layout.SwitchHotkey.GetCanonicalSignature(), out var ext))
            {
                conflicts.Add(new WinHotKeyConflictItem(
                    layout.SwitchHotkey, ext.Signature, KeytileHotkeyOwnerKind.LayoutSwitch,
                    layout.Id, $"레이아웃 전환 · {layout.Name}",
                    ext.Name, ext.DisplayName, ext.ItemType));
            }
        }

        foreach (var tpl in LayoutTemplates.All)
        {
            if (config.BuiltInTemplateHotkeys.TryGetValue(tpl.Id, out var hk) &&
                hk is not null &&
                externalBySig.TryGetValue(hk.GetCanonicalSignature(), out var ext))
            {
                conflicts.Add(new WinHotKeyConflictItem(
                    hk, ext.Signature, KeytileHotkeyOwnerKind.LayoutSwitch,
                    tpl.Id, $"레이아웃 전환 · {LayoutTemplates.GetShortName(tpl.Id)}",
                    ext.Name, ext.DisplayName, ext.ItemType));
            }
        }

        // 4. Active custom layout's zone hotkeys
        var activeLayout = config.GetActiveLayout();
        if (!activeLayout.IsBuiltInTemplate)
        {
            foreach (var zone in activeLayout.Zones)
            {
                if (zone.Hotkey is not null &&
                    externalBySig.TryGetValue(zone.Hotkey.GetCanonicalSignature(), out var ext))
                {
                    conflicts.Add(new WinHotKeyConflictItem(
                        zone.Hotkey, ext.Signature, KeytileHotkeyOwnerKind.CustomZone,
                        zone.Id, $"지정 영역 · {zone.Name}",
                        ext.Name, ext.DisplayName, ext.ItemType));
                }
            }
        }

        return conflicts;
    }

    public static string FormatShortDisplayName(string rawName, string? itemType)
    {
        string clean = rawName.Trim();
        if (clean.Length > 32)
            clean = clean[..31] + "…";

        string? suffix = itemType?.ToLowerInvariant() switch
        {
            "folder" => "폴더",
            "url" => "웹",
            "app" => "앱",
            _ => null
        };

        return suffix is not null ? $"{clean} ({suffix})" : clean;
    }
}
