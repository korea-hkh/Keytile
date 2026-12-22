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
/// Semantic sanitizer for deserialized AppConfig objects (v1 & v2):
/// normalizes profiles, utility hotkeys, gap/margin/theme/excluded apps,
/// zone bounds, duplicate IDs, colors, and policy-violating or duplicate hotkeys.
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
        config.CustomZones ??= [];
        config.ShortcutProfiles ??= [];

        // If caller mutated legacy config.SplitHotkeys directly (e.g., v1 test or unmigrated object), adopt it when profiles empty or single default
        if (config.ShortcutProfiles.Count == 0)
        {
            var prof = ShortcutProfile.CreateDefault();
            if (config.SplitHotkeys is not null)
                prof.SplitHotkeys = new Dictionary<SplitPresetId, HotkeyBinding?>(config.SplitHotkeys);
            config.ShortcutProfiles.Add(prof);
            config.ActiveProfileId = prof.Id;
        }
        else if (config.SplitHotkeys is not null &&
                 config.ShortcutProfiles.Count == 1 &&
                 !ReferenceEquals(config.SplitHotkeys, config.ShortcutProfiles[0].SplitHotkeys))
        {
            // Keep explicit v1-style SplitHotkeys mutations honored when single profile
            bool differs = config.SplitHotkeys.Any(kv =>
                !config.ShortcutProfiles[0].SplitHotkeys.TryGetValue(kv.Key, out var existing) ||
                !Equals(existing, kv.Value));
            if (differs)
            {
                config.ShortcutProfiles[0].SplitHotkeys = new Dictionary<SplitPresetId, HotkeyBinding?>(config.SplitHotkeys);
            }
        }

        // Validate shortcut profiles
        var seenProfileIds = new HashSet<string>(StringComparer.Ordinal);
        var validPresetIds = SplitPresets.All.Select(p => p.Id).ToHashSet();
        var validUtilityIds = UtilityActions.All.Select(a => a.Id).ToHashSet();

        foreach (var profile in config.ShortcutProfiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id) || !seenProfileIds.Add(profile.Id))
            {
                profile.Id = $"profile-{Guid.NewGuid():N}"[..16];
                seenProfileIds.Add(profile.Id);
                warnings.Add($"Replaced duplicate/missing profile ID with '{profile.Id}'.");
            }

            if (string.IsNullOrWhiteSpace(profile.Name))
                profile.Name = "단축키 프로필";
            else if (profile.Name.Length > 32)
                profile.Name = profile.Name[..32];

            profile.SplitHotkeys ??= SplitPresets.CreateEmptyHotkeys();
            profile.UtilityHotkeys ??= UtilityActions.CreateEmptyHotkeys();

            foreach (var preset in SplitPresets.All)
            {
                if (!profile.SplitHotkeys.ContainsKey(preset.Id))
                    profile.SplitHotkeys[preset.Id] = null;
            }
            foreach (var key in profile.SplitHotkeys.Keys.ToList())
            {
                if (!validPresetIds.Contains(key))
                {
                    profile.SplitHotkeys.Remove(key);
                    warnings.Add($"Removed unknown split preset key: {key}.");
                }
            }

            foreach (var util in UtilityActions.All)
            {
                if (!profile.UtilityHotkeys.ContainsKey(util.Id))
                    profile.UtilityHotkeys[util.Id] = null;
            }
            foreach (var key in profile.UtilityHotkeys.Keys.ToList())
            {
                if (!validUtilityIds.Contains(key))
                {
                    profile.UtilityHotkeys.Remove(key);
                    warnings.Add($"Removed unknown utility action key: {key}.");
                }
            }

            // Validate hotkeys within each profile
            var profileUsedSigs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var preset in SplitPresets.All)
            {
                var binding = profile.SplitHotkeys[preset.Id];
                if (binding is null) continue;
                var normalized = new HotkeyBinding(binding.Modifiers, binding.VirtualKey, binding.KeyName);
                var validation = HotkeyValidator.Validate(normalized);
                if (!validation.IsValid)
                {
                    profile.SplitHotkeys[preset.Id] = null;
                    warnings.Add($"Cleared invalid split hotkey for {preset.Id}: {validation.Error}.");
                }
                else if (!profileUsedSigs.Add(normalized.GetCanonicalSignature()))
                {
                    profile.SplitHotkeys[preset.Id] = null;
                    warnings.Add($"Cleared duplicate split hotkey for {preset.Id}.");
                }
                else
                {
                    profile.SplitHotkeys[preset.Id] = normalized;
                }
            }

            foreach (var util in UtilityActions.All)
            {
                var binding = profile.UtilityHotkeys[util.Id];
                if (binding is null) continue;
                var normalized = new HotkeyBinding(binding.Modifiers, binding.VirtualKey, binding.KeyName);
                var validation = HotkeyValidator.Validate(normalized);
                if (!validation.IsValid)
                {
                    profile.UtilityHotkeys[util.Id] = null;
                    warnings.Add($"Cleared invalid utility hotkey for {util.Id}: {validation.Error}.");
                }
                else if (!profileUsedSigs.Add(normalized.GetCanonicalSignature()))
                {
                    profile.UtilityHotkeys[util.Id] = null;
                    warnings.Add($"Cleared duplicate utility hotkey for {util.Id}.");
                }
                else
                {
                    profile.UtilityHotkeys[util.Id] = normalized;
                }
            }
        }

        // Sync active profile and collect active signatures for zone deduplication
        var activeProfile = config.GetActiveProfile();
        config.SyncActiveProfileToLegacySplitHotkeys();

        var activeSignatures = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in activeProfile.SplitHotkeys.Values)
            if (b is not null) activeSignatures.Add(b.GetCanonicalSignature());
        foreach (var b in activeProfile.UtilityHotkeys.Values)
            if (b is not null) activeSignatures.Add(b.GetCanonicalSignature());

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

            zone.Order = i;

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
                else if (!activeSignatures.Add(normalized.GetCanonicalSignature()))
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

        // Validate general v1.2 settings
        var gen = config.General;
        if (!Enum.IsDefined(gen.StartupMode))
        {
            gen.StartupMode = StartupMode.None;
            warnings.Add("Reset invalid StartupMode to None.");
        }
        if (!Enum.IsDefined(gen.Theme))
        {
            gen.Theme = ThemePreference.System;
            warnings.Add("Reset invalid Theme to System.");
        }
        if (!Enum.IsDefined(gen.SnapMode))
        {
            gen.SnapMode = SnapActivationMode.HoldShift;
            warnings.Add("Reset invalid SnapMode to HoldShift.");
        }

        int clampedGap = Math.Clamp(gen.WindowGapPx, 0, 32);
        if (clampedGap != gen.WindowGapPx)
        {
            gen.WindowGapPx = clampedGap;
            warnings.Add("Clamped WindowGapPx to 0..32.");
        }

        int clampedMargin = Math.Clamp(gen.ScreenMarginPx, 0, 32);
        if (clampedMargin != gen.ScreenMarginPx)
        {
            gen.ScreenMarginPx = clampedMargin;
            warnings.Add("Clamped ScreenMarginPx to 0..32.");
        }

        gen.ExcludedProcessNames = (gen.ExcludedProcessNames ?? [])
            .Select(NormalizeProcessName)
            .Where(s => !string.IsNullOrEmpty(s))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ConfigValidationReport(config, warnings);
    }

    public static string NormalizeProcessName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;
        string trimmed = raw.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        return trimmed.Trim();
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
