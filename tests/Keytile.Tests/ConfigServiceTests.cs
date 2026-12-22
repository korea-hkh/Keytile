using System.IO;
using System.Text.Json.Nodes;
using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

public sealed class ConfigServiceTests : IDisposable
{
    private readonly string _tempDir;

    public ConfigServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"keytile-cfg-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void AtomicSave_CreatesLatestBackupAndRespects10MinLongTermSnapshotPolicy()
    {
        var clock = new FakeClock();
        using var svc = new ConfigService(_tempDir, clock);

        var load = svc.Load();
        Assert.Equal(ConfigLoadStatus.CreatedDefault, load.Status);
        Assert.True(File.Exists(svc.ConfigFilePath));
        Assert.True(File.Exists(svc.GetSnapshotPath(1)));

        // Rapid edits within 10 minutes: updates config.bak.latest.json, does NOT flood snapshot.2/3!
        for (int i = 1; i <= 4; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(30));
            svc.Current.CustomZones[0].Name = $"편집 {i}";
            svc.ApplyAndSaveSync(svc.Current);
        }

        Assert.True(File.Exists(svc.LatestBackupPath));
        Assert.False(File.Exists(svc.GetSnapshotPath(2)));

        // Advance >= 10 minutes + change content -> snapshot.1 rotates to snapshot.2!
        clock.Advance(TimeSpan.FromMinutes(11));
        svc.Current.CustomZones[0].Name = "장기 스냅샷 2";
        svc.ApplyAndSaveSync(svc.Current);
        Assert.True(File.Exists(svc.GetSnapshotPath(2)));

        // Advance another 11 minutes + change content -> rotates to snapshot.3!
        clock.Advance(TimeSpan.FromMinutes(11));
        svc.Current.CustomZones[0].Name = "장기 스냅샷 3";
        svc.ApplyAndSaveSync(svc.Current);
        Assert.True(File.Exists(svc.GetSnapshotPath(3)));
    }

    [Fact]
    public void CorruptedConfig_QuarantinesOriginalAndFindsLatestValidBackup()
    {
        var clock = new FakeClock();
        using (var svc = new ConfigService(_tempDir, clock))
        {
            svc.Load();
            svc.Current.CustomZones[0].Name = "보존될 사용자 영역";
            svc.ApplyAndSaveSync(svc.Current, forceSnapshot: true);
        }

        // Corrupt both config.json and config.bak.latest.json -> must fall back to config.snapshot.1.json!
        File.WriteAllText(Path.Combine(_tempDir, "config.json"), "{ invalid json !!!");
        File.WriteAllText(Path.Combine(_tempDir, "config.bak.latest.json"), "{ also invalid !!!");

        using (var svc2 = new ConfigService(_tempDir, clock))
        {
            var result = svc2.Load();
            Assert.Equal(ConfigLoadStatus.CorruptedWithBackupAvailable, result.Status);
            Assert.NotNull(result.CorruptedBackupPath);
            Assert.True(File.Exists(result.CorruptedBackupPath!));
            Assert.Equal(svc2.GetSnapshotPath(1), result.RecoverableBackupPath);
            Assert.Equal("보존될 사용자 영역", result.RecoverableBackupConfig?.CustomZones[0].Name);
        }
    }

    [Fact]
    public void ConfigValidator_SanitizesInvalidDimensionsDuplicateIdsAndForbiddenHotkeys()
    {
        var bad = new AppConfig
        {
            SplitHotkeys = new Dictionary<SplitPresetId, HotkeyBinding?>
            {
                [SplitPresetId.HalfLeft] = new HotkeyBinding([HotkeyModifier.Shift], 0x41, "A"), // illegal 1-mod general key
                [SplitPresetId.HalfRight] = new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], 0x41, "A")
            },
            CustomZones =
            [
                new CustomZone
                {
                    Id = "dup",
                    Name = "",
                    Unit = ZoneUnit.Percentage,
                    X = -20,
                    Y = 95,
                    Width = 0,
                    Height = 150,
                    AccentColor = "not-a-hex",
                    Hotkey = new HotkeyBinding([HotkeyModifier.Control, HotkeyModifier.Alt], 0x41, "A") // duplicates HalfRight
                },
                new CustomZone
                {
                    Id = "dup",
                    Name = "유효 영역",
                    Unit = ZoneUnit.Dip,
                    X = -50,
                    Y = 0,
                    Width = 10,
                    Height = 10
                }
            ]
        };

        var report = ConfigValidator.ValidateAndNormalize(bad);
        Assert.True(report.HadModifications);
        Assert.Null(report.NormalizedConfig.SplitHotkeys[SplitPresetId.HalfLeft]);
        Assert.NotNull(report.NormalizedConfig.SplitHotkeys[SplitPresetId.HalfRight]);
        Assert.Null(report.NormalizedConfig.CustomZones[0].Hotkey); // cleared duplicate
        Assert.NotEqual(report.NormalizedConfig.CustomZones[0].Id, report.NormalizedConfig.CustomZones[1].Id);
        Assert.Equal(CustomZone.DefaultAccentColor, report.NormalizedConfig.CustomZones[0].AccentColor);
        Assert.True(report.NormalizedConfig.CustomZones[1].Width >= LayoutMath.MinDipDimension);
    }

    [Fact]
    public void FlushSync_PersistsPendingDebouncedChangesImmediately()
    {
        var clock = new FakeClock();
        using var svc = new ConfigService(_tempDir, clock, debounceInterval: TimeSpan.FromSeconds(30));
        svc.Load();

        svc.Current.General.HasDismissedQuickStart = true;
        svc.RequestSave();
        svc.FlushSync(); // Must write immediately before 30s debounce fires

        using var reader = new ConfigService(_tempDir, clock);
        var loaded = reader.Load();
        Assert.True(loaded.Config.General.HasDismissedQuickStart);
    }

    private sealed class TestMigration0To1 : IConfigMigration
    {
        public int FromVersion => 0;
        public int ToVersion => 1;
        public JsonObject Migrate(JsonObject root)
        {
            root["general"] = new JsonObject { ["hasDismissedQuickStart"] = true };
            return root;
        }
    }

    [Fact]
    public void MigrationPipeline_UpgradesOlderSchemaVersion()
    {
        File.WriteAllText(Path.Combine(_tempDir, "config.json"), """{ "schemaVersion": 0, "customZones": [] }""");

        using var svc = new ConfigService(_tempDir, migrations: [new TestMigration0To1()]);
        var loaded = svc.Load();

        Assert.Equal(ConfigLoadStatus.LoadedExisting, loaded.Status);
        Assert.Equal(AppConfig.CurrentSchemaVersion, loaded.Config.SchemaVersion);
        Assert.True(loaded.Config.General.HasDismissedQuickStart);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}
