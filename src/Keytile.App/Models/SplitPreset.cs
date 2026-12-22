using System.Text.Json.Serialization;

namespace Keytile.App.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SplitPresetId
{
    HalfLeft,
    HalfRight,
    HalfTop,
    HalfBottom,
    ThirdLeft,
    ThirdCenter,
    ThirdRight,
    TwoThirdsLeft,
    TwoThirdsRight,
    QuarterTopLeft,
    QuarterTopRight,
    QuarterBottomLeft,
    QuarterBottomRight
}

public enum SplitPresetGroup
{
    Half,
    Third,
    TwoThirds,
    Quarter
}

public sealed record SplitPresetDefinition(
    SplitPresetId Id,
    SplitPresetGroup Group,
    string GroupTitle,
    string DisplayName,
    int ColStart,
    int ColEnd,
    int ColCount,
    int RowStart,
    int RowEnd,
    int RowCount,
    HotkeyBinding DefaultHotkey);

public static class SplitPresets
{
    private static readonly HotkeyModifier[] AltShift = [HotkeyModifier.Alt, HotkeyModifier.Shift];
    private static readonly HotkeyModifier[] CtrlAlt = [HotkeyModifier.Control, HotkeyModifier.Alt];

    public static IReadOnlyList<SplitPresetDefinition> All { get; } =
    [
        // 1/2 분할 (4) — Alt + Shift + ←/→/↑/↓
        new(SplitPresetId.HalfLeft, SplitPresetGroup.Half, "1/2 분할", "좌측 절반", 0, 1, 2, 0, 1, 1,
            new HotkeyBinding(AltShift, 0x25, "Left")),
        new(SplitPresetId.HalfRight, SplitPresetGroup.Half, "1/2 분할", "우측 절반", 1, 2, 2, 0, 1, 1,
            new HotkeyBinding(AltShift, 0x27, "Right")),
        new(SplitPresetId.HalfTop, SplitPresetGroup.Half, "1/2 분할", "상단 절반", 0, 1, 1, 0, 1, 2,
            new HotkeyBinding(AltShift, 0x26, "Up")),
        new(SplitPresetId.HalfBottom, SplitPresetGroup.Half, "1/2 분할", "하단 절반", 0, 1, 1, 1, 2, 2,
            new HotkeyBinding(AltShift, 0x28, "Down")),

        // 1/3 분할 (3) — Ctrl + Alt + ←/↓/→
        new(SplitPresetId.ThirdLeft, SplitPresetGroup.Third, "1/3 분할", "좌측 1/3", 0, 1, 3, 0, 1, 1,
            new HotkeyBinding(CtrlAlt, 0x25, "Left")),
        new(SplitPresetId.ThirdCenter, SplitPresetGroup.Third, "1/3 분할", "중앙 1/3", 1, 2, 3, 0, 1, 1,
            new HotkeyBinding(CtrlAlt, 0x28, "Down")),
        new(SplitPresetId.ThirdRight, SplitPresetGroup.Third, "1/3 분할", "우측 1/3", 2, 3, 3, 0, 1, 1,
            new HotkeyBinding(CtrlAlt, 0x27, "Right")),

        // 2/3 분할 (2) — Ctrl + Alt + A/S
        new(SplitPresetId.TwoThirdsLeft, SplitPresetGroup.TwoThirds, "2/3 분할", "좌측 2/3", 0, 2, 3, 0, 1, 1,
            new HotkeyBinding(CtrlAlt, 0x41, "A")),
        new(SplitPresetId.TwoThirdsRight, SplitPresetGroup.TwoThirds, "2/3 분할", "우측 2/3", 1, 3, 3, 0, 1, 1,
            new HotkeyBinding(CtrlAlt, 0x53, "S")),

        // 쿼터뷰 4분할 (4) — Ctrl + Alt + U/I/J/K
        new(SplitPresetId.QuarterTopLeft, SplitPresetGroup.Quarter, "쿼터뷰 (4분할)", "좌상단 1/4", 0, 1, 2, 0, 1, 2,
            new HotkeyBinding(CtrlAlt, 0x55, "U")),
        new(SplitPresetId.QuarterTopRight, SplitPresetGroup.Quarter, "쿼터뷰 (4분할)", "우상단 1/4", 1, 2, 2, 0, 1, 2,
            new HotkeyBinding(CtrlAlt, 0x49, "I")),
        new(SplitPresetId.QuarterBottomLeft, SplitPresetGroup.Quarter, "쿼터뷰 (4분할)", "좌하단 1/4", 0, 1, 2, 1, 2, 2,
            new HotkeyBinding(CtrlAlt, 0x4A, "J")),
        new(SplitPresetId.QuarterBottomRight, SplitPresetGroup.Quarter, "쿼터뷰 (4분할)", "우하단 1/4", 1, 2, 2, 1, 2, 2,
            new HotkeyBinding(CtrlAlt, 0x4B, "K"))
    ];

    public static IReadOnlyDictionary<SplitPresetId, SplitPresetDefinition> ById { get; } =
        All.ToDictionary(p => p.Id);

    public static Dictionary<SplitPresetId, HotkeyBinding?> CreateDefaultHotkeys() =>
        All.ToDictionary(p => p.Id, p => (HotkeyBinding?)p.DefaultHotkey);

    public static Dictionary<SplitPresetId, HotkeyBinding?> CreateEmptyHotkeys() =>
        All.ToDictionary(p => p.Id, _ => (HotkeyBinding?)null);
}
