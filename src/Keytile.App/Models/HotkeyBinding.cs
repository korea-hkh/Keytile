using System.Text.Json.Serialization;

namespace Keytile.App.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum HotkeyModifier
{
    Control,
    Alt,
    Shift
}

/// <summary>
/// Serializable hotkey definition using Win32 VirtualKey as single source of truth.
/// Windows key is strictly prohibited in v1.0.
/// </summary>
public sealed class HotkeyBinding : IEquatable<HotkeyBinding>
{
    public IReadOnlyList<HotkeyModifier> Modifiers { get; init; } = [];
    public int VirtualKey { get; init; }
    public string KeyName { get; init; } = string.Empty;

    [JsonConstructor]
    public HotkeyBinding(IReadOnlyList<HotkeyModifier>? modifiers, int virtualKey, string? keyName)
    {
        Modifiers = NormalizeModifiers(modifiers);
        VirtualKey = virtualKey;
        KeyName = string.IsNullOrWhiteSpace(keyName) ? FormatVirtualKey(virtualKey) : keyName;
    }

    public static IReadOnlyList<HotkeyModifier> NormalizeModifiers(IEnumerable<HotkeyModifier>? modifiers)
    {
        if (modifiers is null)
            return [];

        var list = new List<HotkeyModifier>(3);
        var set = new HashSet<HotkeyModifier>(modifiers);
        if (set.Contains(HotkeyModifier.Control)) list.Add(HotkeyModifier.Control);
        if (set.Contains(HotkeyModifier.Alt)) list.Add(HotkeyModifier.Alt);
        if (set.Contains(HotkeyModifier.Shift)) list.Add(HotkeyModifier.Shift);
        return list;
    }

    public uint GetWin32ModifierFlags(bool includeNoRepeat = true)
    {
        uint flags = includeNoRepeat ? 0x4000u : 0u; // MOD_NOREPEAT
        foreach (var mod in Modifiers)
        {
            flags |= mod switch
            {
                HotkeyModifier.Alt => 0x0001u,     // MOD_ALT
                HotkeyModifier.Control => 0x0002u, // MOD_CONTROL
                HotkeyModifier.Shift => 0x0004u,   // MOD_SHIFT
                _ => 0u
            };
        }
        return flags;
    }

    public string GetCanonicalSignature()
    {
        var modMask = GetWin32ModifierFlags(includeNoRepeat: false);
        return $"{modMask}:{VirtualKey}";
    }

    public string ToDisplayString()
    {
        var parts = new List<string>(4);
        foreach (var mod in Modifiers)
        {
            parts.Add(mod switch
            {
                HotkeyModifier.Control => "Ctrl",
                HotkeyModifier.Alt => "Alt",
                HotkeyModifier.Shift => "Shift",
                _ => mod.ToString()
            });
        }

        parts.Add(FormatDisplayKeyName(VirtualKey, KeyName));
        return string.Join(" + ", parts);
    }

    public static string FormatDisplayKeyName(int vk, string? fallbackKeyName = null) => vk switch
    {
        0x25 => "←",
        0x26 => "↑",
        0x27 => "→",
        0x28 => "↓",
        0x20 => "Space",
        0x0D => "Enter",
        0x09 => "Tab",
        0x08 => "Backspace",
        0x2E => "Delete",
        0x2D => "Insert",
        0x24 => "Home",
        0x23 => "End",
        0x21 => "PgUp",
        0x22 => "PgDn",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => $"Num{vk - 0x60}",
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        0xBA => ";",
        0xBB => "=",
        0xBC => ",",
        0xBD => "-",
        0xBE => ".",
        0xBF => "/",
        0xC0 => "`",
        0xDB => "[",
        0xDC => "\\",
        0xDD => "]",
        0xDE => "'",
        _ => string.IsNullOrWhiteSpace(fallbackKeyName) ? $"VK_{vk:X2}" : fallbackKeyName
    };

    public static string FormatVirtualKey(int vk) => vk switch
    {
        0x25 => "Left",
        0x26 => "Up",
        0x27 => "Right",
        0x28 => "Down",
        >= 0x30 and <= 0x39 => ((char)vk).ToString(),
        >= 0x41 and <= 0x5A => ((char)vk).ToString(),
        >= 0x60 and <= 0x69 => $"NumPad{vk - 0x60}",
        >= 0x70 and <= 0x87 => $"F{vk - 0x6F}",
        _ => FormatDisplayKeyName(vk)
    };

    public bool Equals(HotkeyBinding? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        return VirtualKey == other.VirtualKey &&
               GetWin32ModifierFlags(false) == other.GetWin32ModifierFlags(false);
    }

    public override bool Equals(object? obj) => Equals(obj as HotkeyBinding);

    public override int GetHashCode() =>
        HashCode.Combine(GetWin32ModifierFlags(false), VirtualKey);

    public override string ToString() => ToDisplayString();
}
