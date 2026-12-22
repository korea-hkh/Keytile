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
}

public sealed class AppConfig
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public GeneralSettings General { get; set; } = new();
    public string ActiveProfileId { get; set; } = ShortcutProfile.DefaultProfileId;
    public List<ShortcutProfile> ShortcutProfiles { get; set; } = [ShortcutProfile.CreateDefault()];

    /// <summary>
    /// Mirror of the active profile's split hotkeys (kept in sync for backwards compatibility with v1 code/tests).
    /// </summary>
    public Dictionary<SplitPresetId, HotkeyBinding?> SplitHotkeys { get; set; } = SplitPresets.CreateDefaultHotkeys();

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

    public static AppConfig CreateDefault()
    {
        var defaultProfile = ShortcutProfile.CreateDefault(ShortcutProfile.DefaultProfileId, "설정 1");
        return new AppConfig
        {
            SchemaVersion = CurrentSchemaVersion,
            General = new GeneralSettings(),
            ActiveProfileId = defaultProfile.Id,
            ShortcutProfiles = [defaultProfile],
            SplitHotkeys = defaultProfile.SplitHotkeys,
            CustomZones =
            [
                new CustomZone
                {
                    Id = "zone-center-focus",
                    Name = "집중 작업창",
                    Order = 0,
                    Unit = ZoneUnit.Percentage,
                    X = 15.0,
                    Y = 5.0,
                    Width = 70.0,
                    Height = 90.0,
                    EnableDragSnap = true,
                    AccentColor = CustomZone.DefaultAccentColor,
                    Hotkey = null
                }
            ]
        };
    }

    public AppConfig DeepClone()
    {
        var clonedProfiles = ShortcutProfiles.Select(p => p.DeepClone()).ToList();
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
                ExcludedProcessNames = [.. General.ExcludedProcessNames]
            },
            ActiveProfileId = ActiveProfileId,
            ShortcutProfiles = clonedProfiles,
            CustomZones = CustomZones.Select(z => z.Clone()).ToList()
        };
        clone.SyncActiveProfileToLegacySplitHotkeys();
        return clone;
    }
}
