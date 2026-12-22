using System.Text.Json.Serialization;

namespace Keytile.App.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StartupMode
{
    None,
    CurrentUserRegistry,
    AdminTaskScheduler
}

public sealed class GeneralSettings
{
    public bool EnableShiftDragSnapBeta { get; set; } = true;
    public StartupMode StartupMode { get; set; } = StartupMode.None;
    public bool HasDismissedQuickStart { get; set; }
    public bool SuppressPowerToysWarning { get; set; }
}

public sealed class AppConfig
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public GeneralSettings General { get; set; } = new();
    public Dictionary<SplitPresetId, HotkeyBinding?> SplitHotkeys { get; set; } = SplitPresets.CreateDefaultHotkeys();
    public List<CustomZone> CustomZones { get; set; } = [];

    public static AppConfig CreateDefault() => new()
    {
        SchemaVersion = CurrentSchemaVersion,
        General = new GeneralSettings(),
        SplitHotkeys = SplitPresets.CreateDefaultHotkeys(),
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

    public AppConfig DeepClone() => new()
    {
        SchemaVersion = SchemaVersion,
        General = new GeneralSettings
        {
            EnableShiftDragSnapBeta = General.EnableShiftDragSnapBeta,
            StartupMode = General.StartupMode,
            HasDismissedQuickStart = General.HasDismissedQuickStart,
            SuppressPowerToysWarning = General.SuppressPowerToysWarning
        },
        SplitHotkeys = SplitHotkeys.ToDictionary(
            kv => kv.Key,
            kv => kv.Value is null ? null : new HotkeyBinding(kv.Value.Modifiers, kv.Value.VirtualKey, kv.Value.KeyName)),
        CustomZones = CustomZones.Select(z => z.Clone()).ToList()
    };
}
