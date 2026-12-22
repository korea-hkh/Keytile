using System.Text.Json.Nodes;

namespace Keytile.App.Services;

/// <summary>
/// Extensible JSON schema migration step (used from v1.0 onward for lossless v1.1/v1.2 upgrades).
/// </summary>
public interface IConfigMigration
{
    int FromVersion { get; }
    int ToVersion { get; }
    JsonObject Migrate(JsonObject root);
}

public sealed class ConfigMigrationRunner
{
    private readonly IReadOnlyList<IConfigMigration> _migrations;

    public ConfigMigrationRunner(IEnumerable<IConfigMigration>? migrations = null)
    {
        _migrations = (migrations ?? [])
            .OrderBy(m => m.FromVersion)
            .ToList();
    }

    public (JsonObject Node, bool Migrated) ApplyMigrations(JsonObject root, int targetVersion)
    {
        int currentVersion = root["schemaVersion"]?.GetValue<int>() ?? 1;
        bool migrated = false;

        int guard = 0;
        while (currentVersion < targetVersion && guard++ < 32)
        {
            var step = _migrations.FirstOrDefault(m => m.FromVersion == currentVersion);
            if (step is null)
                break;

            root = step.Migrate(root);
            currentVersion = step.ToVersion;
            root["schemaVersion"] = currentVersion;
            migrated = true;
        }

        return (root, migrated);
    }
}
