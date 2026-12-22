using System.Text.Json.Serialization;

namespace Keytile.App.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum UtilityActionId
{
    MaximizeToggle,
    CenterWindow,
    UndoPlacement,
    MoveToPreviousMonitor,
    MoveToNextMonitor
}

public sealed record UtilityActionDefinition(
    UtilityActionId Id,
    string DisplayName,
    string ShortOsdLabel,
    string Description);

public static class UtilityActions
{
    public static IReadOnlyList<UtilityActionDefinition> All { get; } =
    [
        new(UtilityActionId.MaximizeToggle, "최대화 / 복원 토글", "최대화 토글", "현재 창을 최대화하거나 이전 크기로 복원합니다."),
        new(UtilityActionId.CenterWindow, "화면 중앙 배치", "화면 중앙", "현재 창의 크기를 유지한 채 모니터 중앙으로 이동합니다."),
        new(UtilityActionId.UndoPlacement, "직전 크기 되돌리기 (Undo)", "되돌리기", "방금 전 Keytile로 변경하기 전 위치와 크기로 되돌립니다."),
        new(UtilityActionId.MoveToPreviousMonitor, "이전 모니터로 이동", "이전 모니터", "현재 창을 이전 모니터로 비율을 유지해 이동합니다."),
        new(UtilityActionId.MoveToNextMonitor, "다음 모니터로 이동", "다음 모니터", "현재 창을 다음 모니터로 비율을 유지해 이동합니다.")
    ];

    public static IReadOnlyDictionary<UtilityActionId, UtilityActionDefinition> ById { get; } =
        All.ToDictionary(a => a.Id);

    public static Dictionary<UtilityActionId, HotkeyBinding?> CreateEmptyHotkeys() =>
        All.ToDictionary(a => a.Id, _ => (HotkeyBinding?)null);
}

/// <summary>
/// Named shortcut profile allowing users to switch between multiple hotkey sets (e.g., '설정 1', '빈 단축키', custom sets).
/// </summary>
public sealed class ShortcutProfile
{
    public const string DefaultProfileId = "profile-default";

    public string Id { get; set; } = $"profile-{Guid.NewGuid():N}"[..16];
    public string Name { get; set; } = "설정 1";
    public Dictionary<SplitPresetId, HotkeyBinding?> SplitHotkeys { get; set; } = SplitPresets.CreateDefaultHotkeys();
    public Dictionary<UtilityActionId, HotkeyBinding?> UtilityHotkeys { get; set; } = UtilityActions.CreateEmptyHotkeys();

    public static ShortcutProfile CreateDefault(string id = DefaultProfileId, string name = "설정 1") => new()
    {
        Id = id,
        Name = name,
        SplitHotkeys = SplitPresets.CreateDefaultHotkeys(),
        UtilityHotkeys = UtilityActions.CreateEmptyHotkeys()
    };

    public static ShortcutProfile CreateEmpty(string id, string name = "빈 단축키") => new()
    {
        Id = id,
        Name = name,
        SplitHotkeys = SplitPresets.CreateEmptyHotkeys(),
        UtilityHotkeys = UtilityActions.CreateEmptyHotkeys()
    };

    public ShortcutProfile DeepClone() => new()
    {
        Id = Id,
        Name = Name,
        SplitHotkeys = SplitHotkeys.ToDictionary(
            kv => kv.Key,
            kv => kv.Value is null ? null : new HotkeyBinding(kv.Value.Modifiers, kv.Value.VirtualKey, kv.Value.KeyName)),
        UtilityHotkeys = UtilityHotkeys.ToDictionary(
            kv => kv.Key,
            kv => kv.Value is null ? null : new HotkeyBinding(kv.Value.Modifiers, kv.Value.VirtualKey, kv.Value.KeyName))
    };
}
