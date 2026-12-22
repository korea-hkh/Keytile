using System.Text.Json.Serialization;

namespace Keytile.App.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StartupMode
{
    None,
    CurrentUserRegistry,
    AdminTaskScheduler
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ThemePreference
{
    System,
    Light,
    Dark
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SnapActivationMode
{
    HoldShift,
    ToggleShiftTap
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SnapTargetMode
{
    PerMonitorLayout,
    ActiveLayoutFixed
}

public sealed class GeneralSettings
{
    public bool EnableShiftDragSnapBeta { get; set; } = true;
    public StartupMode StartupMode { get; set; } = StartupMode.None;
    public bool HasDismissedQuickStart { get; set; }
    public bool SuppressPowerToysWarning { get; set; }
    public bool SuppressProfileDeleteWarning { get; set; }

    // v1.2 additions
    public ThemePreference Theme { get; set; } = ThemePreference.System;
    public int WindowGapPx { get; set; }
    public int ScreenMarginPx { get; set; }
    public bool EnableOsdToast { get; set; } = true;
    public bool EnableSplitCycle { get; set; } = true;
    public SnapActivationMode SnapMode { get; set; } = SnapActivationMode.HoldShift;
    public bool SnapToNearestZone { get; set; }
    public bool EnableAdjacentZoneMerge { get; set; } = true;
    public List<string> ExcludedProcessNames { get; set; } = [];

    // v1.3 additions
    public SnapTargetMode SnapTarget { get; set; } = SnapTargetMode.PerMonitorLayout;
    public bool EnableWinHotKeyConflictCheck { get; set; } = true;
    public bool SuppressWinHotKeyWarning { get; set; }
    public bool SuppressLayoutDeleteWarning { get; set; }
    public bool EnableAutoUpdateCheck { get; set; } = true;
    public string? SkippedUpdateVersion { get; set; }
}

public sealed class AppConfig
{
    public const int CurrentSchemaVersion = 3;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public GeneralSettings General { get; set; } = new();
    public string ActiveProfileId { get; set; } = ShortcutProfile.DefaultProfileId;
    public List<ShortcutProfile> ShortcutProfiles { get; set; } = [ShortcutProfile.CreateDefault()];

    /// <summary>
    /// Mirror of the active profile's split hotkeys (kept in sync for backwards compatibility with v1 code/tests).
    /// </summary>
    public Dictionary<SplitPresetId, HotkeyBinding?> SplitHotkeys { get; set; } = SplitPresets.CreateDefaultHotkeys();

    // v1.3 multi-layout sets & per-monitor layout bindings
    public string ActiveLayoutId { get; set; } = LayoutSet.DefaultLayoutId;
    public List<LayoutSet> LayoutSets { get; set; } = [];
    public Dictionary<string, string> MonitorLayoutBindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HotkeyBinding?> BuiltInTemplateHotkeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Mirror of the active custom layout's zones (kept in sync for backwards compatibility with v1/v2 code/tests).
    /// </summary>
    public List<CustomZone> CustomZones { get; set; } = [];

    public ShortcutProfile GetActiveProfile()
    {
        if (ShortcutProfiles.Count == 0)
            ShortcutProfiles.Add(ShortcutProfile.CreateDefault());

        var found = ShortcutProfiles.FirstOrDefault(p => string.Equals(p.Id, ActiveProfileId, StringComparison.Ordinal));
        if (found is null)
        {
            found = ShortcutProfiles[0];
            ActiveProfileId = found.Id;
        }
        return found;
    }

    public void SyncActiveProfileToLegacySplitHotkeys()
    {
        var active = GetActiveProfile();
        SplitHotkeys = active.SplitHotkeys;
    }

    public LayoutSet? FindLayoutById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var custom = LayoutSets.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.Ordinal));
        if (custom is not null)
            return custom;

        return LayoutTemplates.TryGet(id);
    }

    public LayoutSet GetActiveLayout()
    {
        EnsureAtLeastOneCustomLayout();

        var found = FindLayoutById(ActiveLayoutId);
        if (found is null)
        {
            found = LayoutSets[0];
            ActiveLayoutId = found.Id;
        }
        return found;
    }

    public LayoutSet GetPrimaryCustomLayout()
    {
        EnsureAtLeastOneCustomLayout();
        var active = LayoutSets.FirstOrDefault(l => string.Equals(l.Id, ActiveLayoutId, StringComparison.Ordinal));
        return active ?? LayoutSets[0];
    }

    public IReadOnlyList<LayoutSet> GetAllSelectableLayouts()
    {
        EnsureAtLeastOneCustomLayout();
        return LayoutSets;
    }

    public LayoutSet ResolveLayoutForMonitor(MonitorSnapshot? monitor)
    {
        if (General.SnapTarget == SnapTargetMode.PerMonitorLayout &&
            monitor is not null &&
            !string.IsNullOrWhiteSpace(monitor.DeviceName) &&
            MonitorLayoutBindings.TryGetValue(monitor.DeviceName, out string? boundId))
        {
            var bound = FindLayoutById(boundId);
            if (bound is not null)
                return bound;
        }

        return GetActiveLayout();
    }

    public HotkeyBinding? GetLayoutSwitchHotkey(string layoutId)
    {
        if (LayoutTemplates.IsBuiltInTemplateId(layoutId))
            return BuiltInTemplateHotkeys.TryGetValue(layoutId, out var hk) ? hk : null;

        return LayoutSets.FirstOrDefault(l => string.Equals(l.Id, layoutId, StringComparison.Ordinal))?.SwitchHotkey;
    }

    public void SetLayoutSwitchHotkey(string layoutId, HotkeyBinding? binding)
    {
        if (LayoutTemplates.IsBuiltInTemplateId(layoutId))
        {
            if (binding is null)
                BuiltInTemplateHotkeys.Remove(layoutId);
            else
                BuiltInTemplateHotkeys[layoutId] = binding;
            return;
        }

        var layout = LayoutSets.FirstOrDefault(l => string.Equals(l.Id, layoutId, StringComparison.Ordinal));
        if (layout is not null)
            layout.SwitchHotkey = binding;
    }

    public void SyncActiveLayoutToLegacyCustomZones()
    {
        EnsureAtLeastOneCustomLayout();
        var active = GetActiveLayout();
        CustomZones = active.IsBuiltInTemplate ? LayoutSets[0].Zones : active.Zones;
    }

    private void EnsureAtLeastOneCustomLayout()
    {
        if (LayoutSets.Count == 0)
        {
            var initial = new LayoutSet
            {
                Id = LayoutSet.DefaultLayoutId,
                Name = "내 지정 영역",
                Zones = CustomZones ?? []
            };
            LayoutSets.Add(initial);
            if (!LayoutTemplates.IsBuiltInTemplateId(ActiveLayoutId))
                ActiveLayoutId = initial.Id;
        }
    }

    public static AppConfig CreateDefault()
    {
        var defaultProfile = ShortcutProfile.CreateDefault(ShortcutProfile.DefaultProfileId, "설정 1");
        var defaultLayout = LayoutSet.CreateDefault();
        return new AppConfig
        {
            SchemaVersion = CurrentSchemaVersion,
            General = new GeneralSettings(),
            ActiveProfileId = defaultProfile.Id,
            ShortcutProfiles = [defaultProfile],
            SplitHotkeys = defaultProfile.SplitHotkeys,
            ActiveLayoutId = defaultLayout.Id,
            LayoutSets = [defaultLayout],
            MonitorLayoutBindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            BuiltInTemplateHotkeys = new Dictionary<string, HotkeyBinding?>(StringComparer.Ordinal),
            CustomZones = defaultLayout.Zones
        };
    }

    public AppConfig DeepClone()
    {
        var clonedProfiles = ShortcutProfiles.Select(p => p.DeepClone()).ToList();
        var clonedLayouts = LayoutSets.Select(l => l.DeepClone()).ToList();
        var clone = new AppConfig
        {
            SchemaVersion = SchemaVersion,
            General = new GeneralSettings
            {
                EnableShiftDragSnapBeta = General.EnableShiftDragSnapBeta,
                StartupMode = General.StartupMode,
                HasDismissedQuickStart = General.HasDismissedQuickStart,
                SuppressPowerToysWarning = General.SuppressPowerToysWarning,
                SuppressProfileDeleteWarning = General.SuppressProfileDeleteWarning,
                Theme = General.Theme,
                WindowGapPx = General.WindowGapPx,
                ScreenMarginPx = General.ScreenMarginPx,
                EnableOsdToast = General.EnableOsdToast,
                EnableSplitCycle = General.EnableSplitCycle,
                SnapMode = General.SnapMode,
                SnapToNearestZone = General.SnapToNearestZone,
                EnableAdjacentZoneMerge = General.EnableAdjacentZoneMerge,
                ExcludedProcessNames = [.. General.ExcludedProcessNames],
                SnapTarget = General.SnapTarget,
                EnableWinHotKeyConflictCheck = General.EnableWinHotKeyConflictCheck,
                SuppressWinHotKeyWarning = General.SuppressWinHotKeyWarning,
                SuppressLayoutDeleteWarning = General.SuppressLayoutDeleteWarning,
                EnableAutoUpdateCheck = General.EnableAutoUpdateCheck,
                SkippedUpdateVersion = General.SkippedUpdateVersion
            },
            ActiveProfileId = ActiveProfileId,
            ShortcutProfiles = clonedProfiles,
            ActiveLayoutId = ActiveLayoutId,
            LayoutSets = clonedLayouts,
            MonitorLayoutBindings = new Dictionary<string, string>(MonitorLayoutBindings, StringComparer.OrdinalIgnoreCase),
            BuiltInTemplateHotkeys = BuiltInTemplateHotkeys.ToDictionary(
                kv => kv.Key,
                kv => kv.Value is null ? null : new HotkeyBinding(kv.Value.Modifiers, kv.Value.VirtualKey, kv.Value.KeyName),
                StringComparer.Ordinal),
            CustomZones = CustomZones.Select(z => z.Clone()).ToList()
        };
        clone.SyncActiveProfileToLegacySplitHotkeys();
        clone.SyncActiveLayoutToLegacyCustomZones();
        return clone;
    }
}
