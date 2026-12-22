using System.Text.Json.Serialization;

namespace Keytile.App.Models;

/// <summary>
/// Named collection of designated areas (UI term: '레이아웃 세트') that can be switched via
/// dropdown, tray menu, layout-switch hotkey, or automatically per monitor.
/// All layout sets (including template-generated ones) are fully editable.
/// </summary>
public sealed class LayoutSet
{
    public const string DefaultLayoutId = "layout-default";

    public string Id { get; set; } = $"layout-{Guid.NewGuid():N}"[..16];
    public string Name { get; set; } = "내 지정 영역";
    public List<CustomZone> Zones { get; set; } = [];
    public HotkeyBinding? SwitchHotkey { get; set; }

    [JsonIgnore]
    public bool IsBuiltInTemplate { get; init; }

    public static LayoutSet CreateDefault(string id = DefaultLayoutId, string name = "내 지정 영역") => new()
    {
        Id = id,
        Name = name,
        SwitchHotkey = null,
        Zones =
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

    public LayoutSet DeepClone(string? newId = null, string? newName = null, bool clearHotkeys = false) => new()
    {
        Id = newId ?? Id,
        Name = newName ?? Name,
        IsBuiltInTemplate = false,
        SwitchHotkey = clearHotkeys || SwitchHotkey is null
            ? null
            : new HotkeyBinding(SwitchHotkey.Modifiers, SwitchHotkey.VirtualKey, SwitchHotkey.KeyName),
        Zones = Zones.Select((z, idx) =>
        {
            var cloned = z.Clone(
                newId: newId is not null ? $"zone-{Guid.NewGuid():N}"[..17] : z.Id,
                clearHotkey: clearHotkeys,
                clearTemplateSplitBinding: false);
            cloned.Order = idx;
            return cloned;
        }).ToList()
    };
}

/// <summary>
/// Split layout template presets (v1.3): generates editable 1/2, 1/3, and 1/4 zone sets
/// backed by exact integer-fraction hints (0px adjacent gap + WindowGapPx support until manually resized).
/// </summary>
public static class LayoutTemplates
{
    public const string CustomId = "template-custom";
    public const string HalfSplitId = "template-half";
    public const string ThirdSplitId = "template-third";
    public const string QuarterSplitId = "template-quarter";

    public static LayoutSet HalfSplit { get; } = new()
    {
        Id = HalfSplitId,
        Name = "기본 2분할",
        Zones = CreateZones(HalfSplitId)
    };

    public static LayoutSet ThirdSplit { get; } = new()
    {
        Id = ThirdSplitId,
        Name = "기본 3분할",
        Zones = CreateZones(ThirdSplitId)
    };

    public static LayoutSet QuarterSplit { get; } = new()
    {
        Id = QuarterSplitId,
        Name = "기본 4분할",
        Zones = CreateZones(QuarterSplitId)
    };

    public static IReadOnlyList<LayoutSet> All { get; } = [HalfSplit, ThirdSplit, QuarterSplit];

    public static bool IsBuiltInTemplateId(string? id) =>
        !string.IsNullOrEmpty(id) &&
        (string.Equals(id, HalfSplitId, StringComparison.Ordinal) ||
         string.Equals(id, ThirdSplitId, StringComparison.Ordinal) ||
         string.Equals(id, QuarterSplitId, StringComparison.Ordinal));

    public static LayoutSet? TryGet(string? id) => id switch
    {
        HalfSplitId => HalfSplit,
        ThirdSplitId => ThirdSplit,
        QuarterSplitId => QuarterSplit,
        _ => null
    };

    public static string GetShortName(string templateId) => templateId switch
    {
        HalfSplitId => "기본 2분할",
        ThirdSplitId => "기본 3분할",
        QuarterSplitId => "기본 4분할",
        _ => "직접 설정"
    };

    /// <summary>
    /// Creates a fresh editable list of zones for the requested split template.
    /// </summary>
    public static List<CustomZone> CreateZones(string templateId) => templateId switch
    {
        HalfSplitId =>
        [
            CreateTemplateZone("좌측 1/2", 0, 0, 0, 50, 100, SplitPresetId.HalfLeft),
            CreateTemplateZone("우측 1/2", 1, 50, 0, 50, 100, SplitPresetId.HalfRight)
        ],
        ThirdSplitId =>
        [
            CreateTemplateZone("좌측 1/3", 0, 0, 0, 33.3, 100, SplitPresetId.ThirdLeft),
            CreateTemplateZone("중앙 1/3", 1, 33.3, 0, 33.4, 100, SplitPresetId.ThirdCenter),
            CreateTemplateZone("우측 1/3", 2, 66.7, 0, 33.3, 100, SplitPresetId.ThirdRight)
        ],
        QuarterSplitId =>
        [
            CreateTemplateZone("좌상단 1/4", 0, 0, 0, 50, 50, SplitPresetId.QuarterTopLeft),
            CreateTemplateZone("우상단 1/4", 1, 50, 0, 50, 50, SplitPresetId.QuarterTopRight),
            CreateTemplateZone("좌하단 1/4", 2, 0, 50, 50, 50, SplitPresetId.QuarterBottomLeft),
            CreateTemplateZone("우하단 1/4", 3, 50, 50, 50, 50, SplitPresetId.QuarterBottomRight)
        ],
        _ => []
    };

    /// <summary>
    /// Detects if a layout's current zones exactly match an unmodified 2/3/4-split template.
    /// Returns CustomId when edited or custom.
    /// </summary>
    public static string DetectMatchingTemplateId(IReadOnlyList<CustomZone> zones)
    {
        if (zones.Count == 2 &&
            zones[0].TemplateSplitPresetId == SplitPresetId.HalfLeft &&
            zones[1].TemplateSplitPresetId == SplitPresetId.HalfRight)
        {
            return HalfSplitId;
        }

        if (zones.Count == 3 &&
            zones[0].TemplateSplitPresetId == SplitPresetId.ThirdLeft &&
            zones[1].TemplateSplitPresetId == SplitPresetId.ThirdCenter &&
            zones[2].TemplateSplitPresetId == SplitPresetId.ThirdRight)
        {
            return ThirdSplitId;
        }

        if (zones.Count == 4 &&
            zones[0].TemplateSplitPresetId == SplitPresetId.QuarterTopLeft &&
            zones[1].TemplateSplitPresetId == SplitPresetId.QuarterTopRight &&
            zones[2].TemplateSplitPresetId == SplitPresetId.QuarterBottomLeft &&
            zones[3].TemplateSplitPresetId == SplitPresetId.QuarterBottomRight)
        {
            return QuarterSplitId;
        }

        return CustomId;
    }

    private static CustomZone CreateTemplateZone(
        string name,
        int order,
        double x,
        double y,
        double w,
        double h,
        SplitPresetId splitPreset) => new()
    {
        Id = $"zone-{Guid.NewGuid():N}"[..17],
        Name = name,
        Order = order,
        Unit = ZoneUnit.Percentage,
        X = x,
        Y = y,
        Width = w,
        Height = h,
        EnableDragSnap = true,
        AccentColor = CustomZone.DefaultAccentColor,
        Hotkey = null,
        TemplateSplitPresetId = splitPreset
    };
}
