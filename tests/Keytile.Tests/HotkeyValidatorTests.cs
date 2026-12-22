using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

public sealed class HotkeyValidatorTests
{
    [Fact]
    public void WinKey_IsAlwaysRejected()
    {
        var r1 = HotkeyValidator.Validate(new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], 0x41, "A"), winKeyPressed: true);
        Assert.False(r1.IsValid);
        Assert.Equal(HotkeyValidationError.WinKeyForbidden, r1.Error);

        var r2 = HotkeyValidator.Validate(new HotkeyBinding([HotkeyModifier.Control], HotkeyValidator.VkLWin, "LWin"));
        Assert.False(r2.IsValid);
        Assert.Equal(HotkeyValidationError.WinKeyForbidden, r2.Error);
    }

    [Theory]
    [InlineData(HotkeyModifier.Shift, 0x41)]   // Shift + A
    [InlineData(HotkeyModifier.Alt, 0x41)]     // Alt + A
    [InlineData(HotkeyModifier.Control, 0x41)] // Ctrl + A
    [InlineData(HotkeyModifier.Control, 0x25)] // Ctrl + Left
    public void SingleModifierWithGeneralKey_IsRejected(HotkeyModifier mod, int vk)
    {
        var res = HotkeyValidator.Validate(new HotkeyBinding([mod], vk, "Key"));
        Assert.False(res.IsValid);
        Assert.Equal(HotkeyValidationError.RequiresTwoModifiersForGeneralKey, res.Error);
    }

    [Theory]
    [InlineData(HotkeyModifier.Control, 0x70)] // Ctrl + F1
    [InlineData(HotkeyModifier.Alt, 0x77)]     // Alt + F8
    [InlineData(HotkeyModifier.Shift, 0x7B)]   // Shift + F12
    public void SingleModifierWithFunctionKeyF1ToF12_IsAllowed(HotkeyModifier mod, int vk)
    {
        var res = HotkeyValidator.Validate(new HotkeyBinding([mod], vk, "Fn"));
        Assert.True(res.IsValid);
    }

    [Fact]
    public void All13ReservedSystemCombos_AreBlocked()
    {
        var reserved = new[]
        {
            new HotkeyBinding([HotkeyModifier.Alt], HotkeyValidator.VkTab, "Tab"),
            new HotkeyBinding([HotkeyModifier.Alt, HotkeyModifier.Shift], HotkeyValidator.VkTab, "Tab"),
            new HotkeyBinding([HotkeyModifier.Alt], HotkeyValidator.VkF4, "F4"),
            new HotkeyBinding([HotkeyModifier.Alt], HotkeyValidator.VkEscape, "Esc"),
            new HotkeyBinding([HotkeyModifier.Alt], HotkeyValidator.VkSpace, "Space"),
            new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], HotkeyValidator.VkDelete, "Delete"),
            new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Shift], HotkeyValidator.VkEscape, "Esc"),
            new HotkeyBinding([HotkeyModifier.Control], HotkeyValidator.VkEscape, "Esc"),
            new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], HotkeyValidator.VkSnapshot, "PrintScreen"),
            new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], HotkeyValidator.VkPause, "Pause"),
            new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], HotkeyValidator.VkLWin, "LWin"),
            new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], HotkeyValidator.VkRWin, "RWin"),
            new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], HotkeyValidator.VkApps, "Apps")
        };

        foreach (var binding in reserved)
        {
            var res = HotkeyValidator.Validate(binding);
            Assert.False(res.IsValid, $"Expected reserved combo {binding} to be rejected.");
        }
    }

    [Fact]
    public void All13DefaultSplitHotkeys_AreValidAndUnique()
    {
        var defaults = SplitPresets.CreateDefaultHotkeys();
        Assert.Equal(13, defaults.Count);

        var signatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, binding) in defaults)
        {
            Assert.NotNull(binding);
            var res = HotkeyValidator.Validate(binding);
            Assert.True(res.IsValid, $"Default preset {id} ({binding}) failed: {res.Message}");
            Assert.True(signatures.Add(binding!.GetCanonicalSignature()), $"Duplicate default shortcut on {id}");
        }
    }

    [Fact]
    public void ValidateWithDuplicates_DetectsConflictAcrossSplitsAndZones()
    {
        var cfg = AppConfig.CreateDefault();
        var existingHalfLeft = cfg.SplitHotkeys[SplitPresetId.HalfLeft]!;

        var dup = HotkeyValidator.ValidateWithDuplicates(existingHalfLeft, cfg, excludeZoneId: "zone-center-focus");
        Assert.False(dup.IsValid);
        Assert.Equal(HotkeyValidationError.DuplicateBinding, dup.Error);

        // Excluding the same split slot itself allows re-saving the same key
        var selfOk = HotkeyValidator.ValidateWithDuplicates(existingHalfLeft, cfg, excludeSplit: SplitPresetId.HalfLeft);
        Assert.True(selfOk.IsValid);
    }
}
