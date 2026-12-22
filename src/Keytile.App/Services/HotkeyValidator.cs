using Keytile.App.Models;

namespace Keytile.App.Services;

public enum HotkeyValidationError
{
    None,
    WinKeyForbidden,
    NoModifiers,
    ModifierOnlyKey,
    ReservedSystemCombo,
    RequiresTwoModifiersForGeneralKey,
    InvalidVirtualKey,
    DuplicateBinding
}

public sealed record HotkeyValidationResult(
    bool IsValid,
    HotkeyValidationError Error,
    string? Message,
    string? AdvisoryHint = null,
    string? DuplicateTargetLabel = null)
{
    public static HotkeyValidationResult Valid(string? hint = null) =>
        new(true, HotkeyValidationError.None, null, hint);

    public static HotkeyValidationResult Invalid(
        HotkeyValidationError error,
        string message,
        string? duplicateTarget = null) =>
        new(false, error, message, null, duplicateTarget);
}

/// <summary>
/// Validates global shortcut bindings according to PRD/TRD safety policy:
/// - Win key strictly forbidden
/// - 13 reserved OS shortcuts blocked
/// - F1~F12 allow >= 1 modifier; all other general keys require >= 2 modifiers
/// </summary>
public static class HotkeyValidator
{
    // Virtual-Key codes
    public const int VkTab = 0x09;
    public const int VkShift = 0x10;
    public const int VkControl = 0x11;
    public const int VkMenu = 0x12; // Alt
    public const int VkPause = 0x13;
    public const int VkEscape = 0x1B;
    public const int VkSpace = 0x20;
    public const int VkSnapshot = 0x2C; // PrintScreen
    public const int VkDelete = 0x2E;
    public const int VkLWin = 0x5B;
    public const int VkRWin = 0x5C;
    public const int VkApps = 0x5D;
    public const int VkF1 = 0x70;
    public const int VkF4 = 0x73;
    public const int VkF12 = 0x7B;
    public const int VkLShift = 0xA0;
    public const int VkRShift = 0xA1;
    public const int VkLControl = 0xA2;
    public const int VkRControl = 0xA3;
    public const int VkLMenu = 0xA4;
    public const int VkRMenu = 0xA5;

    public static bool IsModifierVirtualKey(int vk) => vk is
        VkShift or VkControl or VkMenu or
        VkLShift or VkRShift or
        VkLControl or VkRControl or
        VkLMenu or VkRMenu or
        VkLWin or VkRWin;

    public static bool IsFunctionKeyF1ToF12(int vk) => vk is >= VkF1 and <= VkF12;

    public static bool IsNumPadKey(int vk) => vk is >= 0x60 and <= 0x6F;

    public static HotkeyValidationResult Validate(
        HotkeyBinding? binding,
        bool winKeyPressed = false)
    {
        if (winKeyPressed)
        {
            return HotkeyValidationResult.Invalid(
                HotkeyValidationError.WinKeyForbidden,
                "Windows 키는 시스템 단축키 충돌 방지를 위해 사용할 수 없습니다.");
        }

        if (binding is null || binding.VirtualKey <= 0 || binding.VirtualKey > 0xFE)
        {
            return HotkeyValidationResult.Invalid(
                HotkeyValidationError.InvalidVirtualKey,
                "유효하지 않은 키입니다.");
        }

        int vk = binding.VirtualKey;
        var mods = HotkeyBinding.NormalizeModifiers(binding.Modifiers);

        // Forbidden standalone/Win/Apps/PrintScreen/Pause keys (part of the 13 reserved combos)
        if (vk is VkLWin or VkRWin)
        {
            return HotkeyValidationResult.Invalid(
                HotkeyValidationError.WinKeyForbidden,
                "Windows 키는 사용할 수 없습니다.");
        }

        if (vk is VkSnapshot or VkPause or VkApps)
        {
            return HotkeyValidationResult.Invalid(
                HotkeyValidationError.ReservedSystemCombo,
                "시스템 예약 키(PrintScreen, Pause, Apps)는 단축키로 지정할 수 없습니다.");
        }

        if (IsModifierVirtualKey(vk))
        {
            return HotkeyValidationResult.Invalid(
                HotkeyValidationError.ModifierOnlyKey,
                "보조키만으로는 단축키를 설정할 수 없습니다. 일반 키를 함께 눌러주세요.");
        }

        if (mods.Count == 0)
        {
            return HotkeyValidationResult.Invalid(
                HotkeyValidationError.NoModifiers,
                "보조키(Ctrl, Alt, Shift)를 함께 조합해 주세요.");
        }

        bool hasCtrl = mods.Contains(HotkeyModifier.Control);
        bool hasAlt = mods.Contains(HotkeyModifier.Alt);
        bool hasShift = mods.Contains(HotkeyModifier.Shift);

        // 13 reserved OS combinations check
        if (IsReservedCombo(hasCtrl, hasAlt, hasShift, vk))
        {
            return HotkeyValidationResult.Invalid(
                HotkeyValidationError.ReservedSystemCombo,
                "Windows 시스템 예약 단축키는 설정할 수 없습니다.");
        }

        // General keys require >= 2 modifiers; F1~F12 allow >= 1 modifier
        if (!IsFunctionKeyF1ToF12(vk) && mods.Count < 2)
        {
            return HotkeyValidationResult.Invalid(
                HotkeyValidationError.RequiresTwoModifiersForGeneralKey,
                "일반 키는 입력 충돌 방지를 위해 보조키(Ctrl·Alt·Shift) 2개 이상과 조합해야 합니다. (F1~F12는 1개 가능)");
        }

        string? hint = null;
        if (IsNumPadKey(vk))
        {
            hint = "넘패드 키는 NumLock이 켜져 있을 때만 동작합니다.";
        }
        else if (!hasCtrl && hasAlt && hasShift)
        {
            hint = "참고: Alt+Shift는 Windows 입력 언어 전환 단축키와 겹칠 수 있습니다.";
        }

        return HotkeyValidationResult.Valid(hint);
    }

    public static bool IsReservedCombo(bool hasCtrl, bool hasAlt, bool hasShift, int vk)
    {
        // Alt+Tab, Alt+Shift+Tab
        if (!hasCtrl && hasAlt && vk == VkTab) return true;
        // Alt+F4
        if (!hasCtrl && hasAlt && !hasShift && vk == VkF4) return true;
        // Alt+Esc
        if (!hasCtrl && hasAlt && !hasShift && vk == VkEscape) return true;
        // Alt+Space
        if (!hasCtrl && hasAlt && !hasShift && vk == VkSpace) return true;
        // Ctrl+Alt+Delete
        if (hasCtrl && hasAlt && !hasShift && vk == VkDelete) return true;
        // Ctrl+Shift+Esc
        if (hasCtrl && !hasAlt && hasShift && vk == VkEscape) return true;
        // Ctrl+Esc
        if (hasCtrl && !hasAlt && !hasShift && vk == VkEscape) return true;
        // PrintScreen, Pause, LWin, RWin, Apps (any modifier combination)
        if (vk is VkSnapshot or VkPause or VkLWin or VkRWin or VkApps) return true;

        return false;
    }

    public static HotkeyValidationResult ValidateWithDuplicates(
        HotkeyBinding candidate,
        AppConfig config,
        SplitPresetId? excludeSplit = null,
        string? excludeZoneId = null,
        bool winKeyPressed = false,
        UtilityActionId? excludeUtility = null,
        string? excludeLayoutSwitchId = null,
        string? targetLayoutId = null)
    {
        var baseResult = Validate(candidate, winKeyPressed);
        if (!baseResult.IsValid)
            return baseResult;

        string sig = candidate.GetCanonicalSignature();
        var activeProfile = config.GetActiveProfile();

        foreach (var (presetId, binding) in activeProfile.SplitHotkeys)
        {
            if (excludeSplit.HasValue && presetId == excludeSplit.Value)
                continue;
            if (binding is not null && binding.GetCanonicalSignature() == sig)
            {
                string label = SplitPresets.ById.TryGetValue(presetId, out var def)
                    ? $"기본 분할 ({def.DisplayName})"
                    : presetId.ToString();
                return HotkeyValidationResult.Invalid(
                    HotkeyValidationError.DuplicateBinding,
                    $"'{label}'에서 이미 사용 중인 단축키입니다.",
                    label);
            }
        }

        foreach (var (utilId, binding) in activeProfile.UtilityHotkeys)
        {
            if (excludeUtility.HasValue && utilId == excludeUtility.Value)
                continue;
            if (binding is not null && binding.GetCanonicalSignature() == sig)
            {
                string label = UtilityActions.ById.TryGetValue(utilId, out var def)
                    ? $"유틸리티 ({def.DisplayName})"
                    : utilId.ToString();
                return HotkeyValidationResult.Invalid(
                    HotkeyValidationError.DuplicateBinding,
                    $"'{label}'에서 이미 사용 중인 단축키입니다.",
                    label);
            }
        }

        // Check all layout switch hotkeys (custom layouts + built-in split templates)
        foreach (var layout in config.LayoutSets)
        {
            if (excludeLayoutSwitchId is not null && string.Equals(layout.Id, excludeLayoutSwitchId, StringComparison.Ordinal))
                continue;
            if (layout.SwitchHotkey is not null && layout.SwitchHotkey.GetCanonicalSignature() == sig)
            {
                string label = $"레이아웃 전환 ({layout.Name})";
                return HotkeyValidationResult.Invalid(
                    HotkeyValidationError.DuplicateBinding,
                    $"'{label}'에서 이미 사용 중인 단축키입니다.",
                    label);
            }
        }

        foreach (var tpl in LayoutTemplates.All)
        {
            if (excludeLayoutSwitchId is not null && string.Equals(tpl.Id, excludeLayoutSwitchId, StringComparison.Ordinal))
                continue;
            if (config.BuiltInTemplateHotkeys.TryGetValue(tpl.Id, out var hk) &&
                hk is not null &&
                hk.GetCanonicalSignature() == sig)
            {
                string label = $"레이아웃 전환 ({LayoutTemplates.GetShortName(tpl.Id)})";
                return HotkeyValidationResult.Invalid(
                    HotkeyValidationError.DuplicateBinding,
                    $"'{label}'에서 이미 사용 중인 단축키입니다.",
                    label);
            }
        }

        // Check zones in the target layout (or active custom layout / legacy CustomZones)
        IEnumerable<CustomZone> zonesToCheck;
        if (!string.IsNullOrEmpty(targetLayoutId))
        {
            zonesToCheck = config.FindLayoutById(targetLayoutId)?.Zones ?? [];
        }
        else if (config.LayoutSets.Count > 0)
        {
            var activeLay = config.GetActiveLayout();
            zonesToCheck = activeLay.IsBuiltInTemplate ? [] : activeLay.Zones;
        }
        else
        {
            zonesToCheck = config.CustomZones;
        }

        foreach (var zone in zonesToCheck)
        {
            if (excludeZoneId is not null && string.Equals(zone.Id, excludeZoneId, StringComparison.Ordinal))
                continue;
            if (zone.Hotkey is not null && zone.Hotkey.GetCanonicalSignature() == sig)
            {
                string label = $"지정 영역 ({zone.Name})";
                return HotkeyValidationResult.Invalid(
                    HotkeyValidationError.DuplicateBinding,
                    $"'{label}'에서 이미 사용 중인 단축키입니다.",
                    label);
            }
        }

        return baseResult;
    }
}
