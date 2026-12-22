using System.Text.Json.Serialization;

namespace Keytile.App.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ZoneUnit
{
    Percentage,
    Dip
}

/// <summary>
/// Internal model for a user-defined designated area (UI term: '지정 영역').
/// </summary>
public sealed class CustomZone
{
    public const string DefaultAccentColor = "#0066CC";

    public string Id { get; set; } = $"zone-{Guid.NewGuid():N}"[..17];
    public string Name { get; set; } = "새 지정 영역";
    public int Order { get; set; }
    public ZoneUnit Unit { get; set; } = ZoneUnit.Percentage;
    public double X { get; set; } = 15.0;
    public double Y { get; set; } = 10.0;
    public double Width { get; set; } = 70.0;
    public double Height { get; set; } = 80.0;
    public bool EnableDragSnap { get; set; } = true;
    public string AccentColor { get; set; } = DefaultAccentColor;
    public HotkeyBinding? Hotkey { get; set; }

    /// <summary>
    /// Optional exact integer-fraction binding for split templates (v1.3).
    /// When set, LayoutMath delegates directly to ComputeSplitRect for 0px adjacent gaps &amp; WindowGapPx support.
    /// Automatically cleared to null when the user manually moves, resizes, or edits X/Y/Width/Height/Unit.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SplitPresetId? TemplateSplitPresetId { get; set; }

    public CustomZone Clone(
        string? newId = null,
        string? newName = null,
        bool clearHotkey = false,
        bool clearTemplateSplitBinding = false) => new()
    {
        Id = newId ?? Id,
        Name = newName ?? Name,
        Order = Order,
        Unit = Unit,
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        EnableDragSnap = EnableDragSnap,
        AccentColor = AccentColor,
        TemplateSplitPresetId = clearTemplateSplitBinding ? null : TemplateSplitPresetId,
        Hotkey = clearHotkey || Hotkey is null
            ? null
            : new HotkeyBinding(Hotkey.Modifiers, Hotkey.VirtualKey, Hotkey.KeyName)
    };
}
