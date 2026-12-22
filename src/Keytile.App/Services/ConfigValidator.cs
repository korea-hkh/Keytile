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
/// Semantic sanitizer for deserialized AppConfig objects (v1, v2 & v3):
/// normalizes profiles, utility hotkeys, multi-layout sets, per-monitor bindings,
/// built-in template switch hotkeys, gap/margin/theme/excluded apps,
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
        config.LayoutSets ??= [];
        config.MonitorLayoutBindings ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        config.BuiltInTemplateHotkeys ??= new Dictionary<string, HotkeyBinding?>(StringComparer.Ordinal);

        // Adopt legacy v1 SplitHotkeys if caller mutated it directly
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
            bool differs = config.SplitHotkeys.Any(kv =>
                !config.ShortcutProfiles[0].SplitHotkeys.TryGetValue(kv.Key, out var existing) ||
                !Equals(existing, kv.Value));
            if (differs)
            {
                config.ShortcutProfiles[0].SplitHotkeys = new Dictionary<SplitPresetId, HotkeyBinding?>(config.SplitHotkeys);
            }
        }

        // Adopt legacy v1/v2 CustomZones if LayoutSets is empty or single default diverged
        if (config.LayoutSets.Count == 0)
        {
            var defaultLayout = new LayoutSet
            {
                Id = LayoutSet.DefaultLayoutId,
                Name = "내 지정 영역",
                Zones = config.CustomZones.Where(z => z is not null).ToList()
            };
            config.LayoutSets.Add(defaultLayout);
            if (!LayoutTemplates.IsBuiltInTemplateId(config.ActiveLayoutId))
                config.ActiveLayoutId = defaultLayout.Id;
        }
        else if (config.LayoutSets.Count == 1 &&
                 config.CustomZones.Count > 0 &&
                 !ReferenceEquals(config.CustomZones, config.LayoutSets[0].Zones) &&
                 config.LayoutSets[0].Zones.Count == 0)
        {
            config.LayoutSets[0].Zones = config.CustomZones.Where(z => z is not null).ToList();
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

        // Sync active profile and collect active signatures for global hotkey deduplication
        var activeProfile = config.GetActiveProfile();
        config.SyncActiveProfileToLegacySplitHotkeys();

        var globalReservedSigs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in activeProfile.SplitHotkeys.Values)
            if (b is not null) globalReservedSigs.Add(b.GetCanonicalSignature());
        foreach (var b in activeProfile.UtilityHotkeys.Values)
            if (b is not null) globalReservedSigs.Add(b.GetCanonicalSignature());

        // Validate custom layout sets (IDs, names, switch hotkeys)
        var seenLayoutIds = new HashSet<string>(StringComparer.Ordinal);
        var cleanLayouts = config.LayoutSets.Where(l => l is not null).ToList();
        if (cleanLayouts.Count == 0)
            cleanLayouts.Add(LayoutSet.CreateDefault());

        for (int li = 0; li < cleanLayouts.Count; li++)
        {
            var layout = cleanLayouts[li];
            if (string.IsNullOrWhiteSpace(layout.Id) ||
                LayoutTemplates.IsBuiltInTemplateId(layout.Id) ||
                !seenLayoutIds.Add(layout.Id))
            {
                string oldId = layout.Id;
                layout.Id = $"layout-{Guid.NewGuid():N}"[..16];
                seenLayoutIds.Add(layout.Id);
                warnings.Add($"Replaced invalid/duplicate layout ID '{oldId}' with '{layout.Id}'.");
            }

            if (string.IsNullOrWhiteSpace(layout.Name))
                layout.Name = $"레이아웃 {li + 1}";
            else if (layout.Name.Length > 32)
                layout.Name = layout.Name[..32];

            if (layout.SwitchHotkey is not null)
            {
                var normalized = new HotkeyBinding(layout.SwitchHotkey.Modifiers, layout.SwitchHotkey.VirtualKey, layout.SwitchHotkey.KeyName);
                var validation = HotkeyValidator.Validate(normalized);
                if (!validation.IsValid)
                {
                    layout.SwitchHotkey = null;
                    warnings.Add($"Cleared invalid switch hotkey on layout '{layout.Id}': {validation.Error}.");
                }
                else if (!globalReservedSigs.Add(normalized.GetCanonicalSignature()))
                {
                    layout.SwitchHotkey = null;
                    warnings.Add($"Cleared duplicate switch hotkey on layout '{layout.Id}'.");
                }
                else
                {
                    layout.SwitchHotkey = normalized;
                }
            }
        }

        // Validate built-in template switch hotkeys
        var cleanTemplateHotkeys = new Dictionary<string, HotkeyBinding?>(StringComparer.Ordinal);
        foreach (var (tplId, hk) in config.BuiltInTemplateHotkeys)
        {
            if (!LayoutTemplates.IsBuiltInTemplateId(tplId) || hk is null)
                continue;
            var normalized = new HotkeyBinding(hk.Modifiers, hk.VirtualKey, hk.KeyName);
            var validation = HotkeyValidator.Validate(normalized);
            if (!validation.IsValid)
            {
                warnings.Add($"Cleared invalid switch hotkey on built-in template '{tplId}': {validation.Error}.");
                continue;
            }
            if (!globalReservedSigs.Add(normalized.GetCanonicalSignature()))
            {
                warnings.Add($"Cleared duplicate switch hotkey on built-in template '{tplId}'.");
                continue;
            }
            cleanTemplateHotkeys[tplId] = normalized;
        }
        config.BuiltInTemplateHotkeys = cleanTemplateHotkeys;

        // Validate zones inside each custom layout set
        foreach (var layout in cleanLayouts)
        {
            var layoutSignatures = new HashSet<string>(globalReservedSigs, StringComparer.Ordinal);
            var seenZoneIds = new HashSet<string>(StringComparer.Ordinal);
            var orderedZones = (layout.Zones ?? [])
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
                    else if (!layoutSignatures.Add(normalized.GetCanonicalSignature()))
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

            layout.Zones = orderedZones;
        }

        config.LayoutSets = cleanLayouts;

        // Materialize any legacy read-only template IDs referenced by ActiveLayoutId or MonitorLayoutBindings
        // into normal editable LayoutSets so all layouts remain 100% editable.
        string MaterializeLegacyTemplateIfNeeded(string layoutId)
        {
            if (!LayoutTemplates.IsBuiltInTemplateId(layoutId))
                return layoutId;

            string editableId = $"layout-{layoutId}";
            if (!config.LayoutSets.Any(l => string.Equals(l.Id, editableId, StringComparison.Ordinal)))
            {
                var materialized = new LayoutSet
                {
                    Id = editableId,
                    Name = LayoutTemplates.GetShortName(layoutId),
                    Zones = LayoutTemplates.CreateZones(layoutId),
                    SwitchHotkey = config.BuiltInTemplateHotkeys.TryGetValue(layoutId, out var hk) ? hk : null
                };
                config.LayoutSets.Add(materialized);
                config.BuiltInTemplateHotkeys.Remove(layoutId);
            }
            return editableId;
        }

        if (LayoutTemplates.IsBuiltInTemplateId(config.ActiveLayoutId))
            config.ActiveLayoutId = MaterializeLegacyTemplateIfNeeded(config.ActiveLayoutId);

        // Ensure ActiveLayoutId is valid
        if (config.FindLayoutById(config.ActiveLayoutId) is null)
            config.ActiveLayoutId = config.LayoutSets[0].Id;

        // Clean up dangling per-monitor layout bindings
        var cleanBindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (monKey, rawLayoutId) in config.MonitorLayoutBindings)
        {
            if (string.IsNullOrWhiteSpace(monKey))
                continue;
            string resolvedId = MaterializeLegacyTemplateIfNeeded(rawLayoutId);
            if (config.FindLayoutById(resolvedId) is not null)
                cleanBindings[monKey.Trim()] = resolvedId;
            else
                warnings.Add($"Removed stale monitor layout binding '{monKey}' -> '{rawLayoutId}'.");
        }
        config.MonitorLayoutBindings = cleanBindings;
        config.SyncActiveLayoutToLegacyCustomZones();

        // Validate general v1.2 & v1.3 settings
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
        if (!Enum.IsDefined(gen.SnapTarget))
        {
            gen.SnapTarget = SnapTargetMode.PerMonitorLayout;
            warnings.Add("Reset invalid SnapTarget to PerMonitorLayout.");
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
