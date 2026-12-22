using System.Text.Json.Nodes;
using Keytile.App.Models;

namespace Keytile.App.Services;

/// <summary>
/// Lossless schema migration from v2 (v1.2 single customZones list) to v3
/// (v1.3 multi-layout sets, per-monitor layout bindings, and WinHotKey conflict settings).
/// </summary>
public sealed class ConfigMigrationV2ToV3 : IConfigMigration
{
    public int FromVersion => 2;
    public int ToVersion => 3;

    public JsonObject Migrate(JsonObject root)
    {
        if (root["layoutSets"] is not JsonArray layoutSets || layoutSets.Count == 0)
        {
            var zonesClone = root["customZones"]?.DeepClone() as JsonArray ?? new JsonArray();
            var defaultLayout = new JsonObject
            {
                ["id"] = LayoutSet.DefaultLayoutId,
                ["name"] = "내 지정 영역",
                ["zones"] = zonesClone,
                ["switchHotkey"] = null
            };

            root["layoutSets"] = new JsonArray(defaultLayout);
            root["activeLayoutId"] = LayoutSet.DefaultLayoutId;
        }

        root["monitorLayoutBindings"] ??= new JsonObject();
        root["builtInTemplateHotkeys"] ??= new JsonObject();

        if (root["general"] is JsonObject gen)
        {
            gen["snapTarget"] ??= nameof(SnapTargetMode.PerMonitorLayout);
            gen["enableWinHotKeyConflictCheck"] ??= true;
            gen["suppressWinHotKeyWarning"] ??= false;
            gen["suppressLayoutDeleteWarning"] ??= false;
        }

        root["schemaVersion"] = 3;
        return root;
    }
}
