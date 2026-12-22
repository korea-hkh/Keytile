using System.Text.RegularExpressions;
using Keytile.App.Models;

namespace Keytile.App.Services;

public sealed record ConfigValidationReport(
    AppConfig NormalizedConfig,
    IReadOnlyList<string> Warnings)
{
    public bool HadModifications => Warnings.Count > 0;
}

/// <summary>
/// Semantic sanitizer for deserialized AppConfig objects:
/// fixes negative/zero dimensions, out-of-range percentages, duplicate zone IDs,
/// invalid hex colors, and policy-violating or duplicate hotkeys.
/// </summary>
public static partial class ConfigValidator
{
    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColorRegex();

    public static ConfigValidationReport ValidateAndNormalize(AppConfig? raw)
    {
        var warnings = new List<string>();
        var config = raw ?? AppConfig.CreateDefault();
        if (raw is null)
            warnings.Add("Config was null; initialized defaults.");

        config.SchemaVersion = Math.Max(AppConfig.CurrentSchemaVersion, config.SchemaVersion);
        config.General ??= new GeneralSettings();
        config.SplitHotkeys ??= SplitPresets.CreateDefaultHotkeys();
        config.CustomZones ??= [];

        // Ensure all 13 split presets exist as keys
        foreach (var preset in SplitPresets.All)
        {
            if (!config.SplitHotkeys.ContainsKey(preset.Id))
            {
                config.SplitHotkeys[preset.Id] = null;
            }
        }

        // Remove any unknown enum values
        var validPresetIds = SplitPresets.All.Select(p => p.Id).ToHashSet();
        foreach (var key in config.SplitHotkeys.Keys.ToList())
        {
            if (!validPresetIds.Contains(key))
            {
                config.SplitHotkeys.Remove(key);
                warnings.Add($"Removed unknown split preset key: {key}.");
            }
        }

        var usedSignatures = new HashSet<string>(StringComparer.Ordinal);

        // Validate split hotkeys
        foreach (var preset in SplitPresets.All)
        {
            var binding = config.SplitHotkeys[preset.Id];
            if (binding is null) continue;

            var normalized = new HotkeyBinding(binding.Modifiers, binding.VirtualKey, binding.KeyName);
            var validation = HotkeyValidator.Validate(normalized);
            if (!validation.IsValid)
            {
                config.SplitHotkeys[preset.Id] = null;
                warnings.Add($"Cleared invalid split hotkey for {preset.Id}: {validation.Error}.");
                continue;
            }

            string sig = normalized.GetCanonicalSignature();
            if (!usedSignatures.Add(sig))
            {
                config.SplitHotkeys[preset.Id] = null;
                warnings.Add($"Cleared duplicate split hotkey for {preset.Id}.");
                continue;
            }

            config.SplitHotkeys[preset.Id] = normalized;
        }

        // Validate and normalize custom zones
        var seenZoneIds = new HashSet<string>(StringComparer.Ordinal);
        var orderedZones = config.CustomZones
            .Where(z => z is not null)
            .OrderBy(z => z.Order)
            .ToList();

        for (int i = 0; i < orderedZones.Count; i++)
        {
            var zone = orderedZones[i];

            if (string.IsNullOrWhiteSpace(zone.Id) || !seenZoneIds.Add(zone.Id))
            {
                string oldId = zone.Id;
                zone.Id = $"zone-{Guid.NewGuid():N}"[..17];
                seenZoneIds.Add(zone.Id);
                warnings.Add($"Replaced missing/duplicate zone id '{oldId}' with '{zone.Id}'.");
            }

            if (string.IsNullOrWhiteSpace(zone.Name))
            {
                zone.Name = $"지정 영역 {i + 1}";
                warnings.Add($"Assigned default name to zone '{zone.Id}'.");
            }
            else if (zone.Name.Length > 40)
            {
                zone.Name = zone.Name[..40];
                warnings.Add($"Truncated long name on zone '{zone.Id}'.");
            }

            if (zone.Order != i)
            {
                zone.Order = i;
            }

            if (!Enum.IsDefined(zone.Unit))
            {
                zone.Unit = ZoneUnit.Percentage;
                warnings.Add($"Reset invalid unit on zone '{zone.Id}' to Percentage.");
            }

            NormalizeZoneDimensions(zone, warnings);

            if (string.IsNullOrWhiteSpace(zone.AccentColor) || !HexColorRegex().IsMatch(zone.AccentColor))
            {
                zone.AccentColor = CustomZone.DefaultAccentColor;
                warnings.Add($"Reset invalid accentColor on zone '{zone.Id}'.");
            }

            if (zone.Hotkey is not null)
            {
                var normalized = new HotkeyBinding(zone.Hotkey.Modifiers, zone.Hotkey.VirtualKey, zone.Hotkey.KeyName);
                var validation = HotkeyValidator.Validate(normalized);
                if (!validation.IsValid)
                {
                    zone.Hotkey = null;
                    warnings.Add($"Cleared invalid hotkey on zone '{zone.Id}': {validation.Error}.");
                }
                else if (!usedSignatures.Add(normalized.GetCanonicalSignature()))
                {
                    zone.Hotkey = null;
                    warnings.Add($"Cleared duplicate hotkey on zone '{zone.Id}'.");
                }
                else
                {
                    zone.Hotkey = normalized;
                }
            }
        }

        config.CustomZones = orderedZones;

        if (!Enum.IsDefined(config.General.StartupMode))
        {
            config.General.StartupMode = StartupMode.None;
            warnings.Add("Reset invalid StartupMode to None.");
        }

        return new ConfigValidationReport(config, warnings);
    }

    private static void NormalizeZoneDimensions(CustomZone zone, List<string> warnings)
    {
        if (zone.Unit == ZoneUnit.Percentage)
        {
            double origX = zone.X, origY = zone.Y, origW = zone.Width, origH = zone.Height;

            if (double.IsNaN(zone.Width) || double.IsInfinity(zone.Width) || zone.Width <= 0)
                zone.Width = 50.0;
            if (double.IsNaN(zone.Height) || double.IsInfinity(zone.Height) || zone.Height <= 0)
                zone.Height = 50.0;
            if (double.IsNaN(zone.X) || double.IsInfinity(zone.X))
                zone.X = 0.0;
            if (double.IsNaN(zone.Y) || double.IsInfinity(zone.Y))
                zone.Y = 0.0;

            zone.Width = Math.Clamp(zone.Width, 5.0, 100.0);
            zone.Height = Math.Clamp(zone.Height, 5.0, 100.0);
            zone.X = Math.Clamp(zone.X, 0.0, 100.0 - zone.Width);
            zone.Y = Math.Clamp(zone.Y, 0.0, 100.0 - zone.Height);

            if (Math.Abs(origX - zone.X) > 0.001 || Math.Abs(origY - zone.Y) > 0.001 ||
                Math.Abs(origW - zone.Width) > 0.001 || Math.Abs(origH - zone.Height) > 0.001)
            {
                warnings.Add($"Clamped percentage bounds on zone '{zone.Id}'.");
            }
        }
        else
        {
            double origX = zone.X, origY = zone.Y, origW = zone.Width, origH = zone.Height;

            if (double.IsNaN(zone.Width) || double.IsInfinity(zone.Width) || zone.Width < LayoutMath.MinDipDimension)
                zone.Width = Math.Max(LayoutMath.MinDipDimension, double.IsFinite(zone.Width) ? zone.Width : 800.0);
            if (double.IsNaN(zone.Height) || double.IsInfinity(zone.Height) || zone.Height < LayoutMath.MinDipDimension)
                zone.Height = Math.Max(LayoutMath.MinDipDimension, double.IsFinite(zone.Height) ? zone.Height : 600.0);
            if (double.IsNaN(zone.X) || double.IsInfinity(zone.X) || zone.X < 0)
                zone.X = 0.0;
            if (double.IsNaN(zone.Y) || double.IsInfinity(zone.Y) || zone.Y < 0)
                zone.Y = 0.0;

            zone.Width = Math.Min(zone.Width, 16000.0);
            zone.Height = Math.Min(zone.Height, 16000.0);
            zone.X = Math.Min(zone.X, 16000.0);
            zone.Y = Math.Min(zone.Y, 16000.0);

            if (Math.Abs(origX - zone.X) > 0.001 || Math.Abs(origY - zone.Y) > 0.001 ||
                Math.Abs(origW - zone.Width) > 0.001 || Math.Abs(origH - zone.Height) > 0.001)
            {
                warnings.Add($"Clamped DIP bounds on zone '{zone.Id}'.");
            }
        }
    }
}
