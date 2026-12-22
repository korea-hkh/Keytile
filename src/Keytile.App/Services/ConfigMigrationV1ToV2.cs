using System.Text.Json.Nodes;
using Keytile.App.Models;

namespace Keytile.App.Services;

/// <summary>
/// Lossless schema migration from v1 (v1.0/v1.1 single splitHotkeys) to v2 (v1.2 multi-profile + utility hotkeys).
/// </summary>
public sealed class ConfigMigrationV1ToV2 : IConfigMigration
{
    public int FromVersion => 1;
    public int ToVersion => 2;

    public JsonObject Migrate(JsonObject root)
    {
        if (root["shortcutProfiles"] is not JsonArray profiles || profiles.Count == 0)
        {
            var splitClone = root["splitHotkeys"]?.DeepClone() as JsonObject ?? new JsonObject();
            var defaultProfile = new JsonObject
            {
                ["id"] = ShortcutProfile.DefaultProfileId,
                ["name"] = "설정 1",
                ["splitHotkeys"] = splitClone,
                ["utilityHotkeys"] = new JsonObject()
            };

            root["shortcutProfiles"] = new JsonArray(defaultProfile);
            root["activeProfileId"] = ShortcutProfile.DefaultProfileId;
        }

        if (root["general"] is JsonObject gen)
        {
            gen["theme"] ??= nameof(ThemePreference.System);
            gen["windowGapPx"] ??= 0;
            gen["screenMarginPx"] ??= 0;
            gen["enableOsdToast"] ??= true;
            gen["enableSplitCycle"] ??= true;
            gen["snapMode"] ??= nameof(SnapActivationMode.HoldShift);
            gen["snapToNearestZone"] ??= false;
            gen["enableAdjacentZoneMerge"] ??= true;
            gen["excludedProcessNames"] ??= new JsonArray();
        }

        root["schemaVersion"] = 2;
        return root;
    }
}
