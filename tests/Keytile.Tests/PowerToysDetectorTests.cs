using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

internal sealed class FakePowerToysEnvironment : IPowerToysEnvironment
{
    public bool Running { get; set; }
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsPowerToysRunning() => Running;
    public string GetPowerToysSettingsPath() => @"C:\Mock\PowerToys\settings.json";
    public string GetFancyZonesSettingsPath() => @"C:\Mock\PowerToys\FancyZones\settings.json";
    public bool FileExists(string path) => Files.ContainsKey(path);
    public string ReadAllText(string path) => Files[path];
}

public sealed class PowerToysDetectorTests
{
    [Fact]
    public void NotRunning_ReturnsNoConflict()
    {
        var env = new FakePowerToysEnvironment { Running = false };
        var res = new PowerToysDetector(env).Detect();
        Assert.Equal(PowerToysConflictStatus.NoConflict, res.Status);
    }

    [Fact]
    public void RunningButFancyZonesDisabled_ReturnsNoConflict()
    {
        var env = new FakePowerToysEnvironment { Running = true };
        env.Files[env.GetPowerToysSettingsPath()] = """{ "enabled": { "FancyZones": false } }""";

        var res = new PowerToysDetector(env).Detect();
        Assert.Equal(PowerToysConflictStatus.NoConflict, res.Status);
    }

    [Fact]
    public void FancyZonesEnabledAndShiftDragTrue_ReturnsDirectShiftDragConflict()
    {
        var env = new FakePowerToysEnvironment { Running = true };
        env.Files[env.GetPowerToysSettingsPath()] = """{ "enabled": { "FancyZones": true } }""";
        env.Files[env.GetFancyZonesSettingsPath()] = """{ "properties": { "fancyzones_shiftDrag": { "value": true } } }""";

        var res = new PowerToysDetector(env).Detect();
        Assert.Equal(PowerToysConflictStatus.DirectShiftDragConflict, res.Status);
    }

    [Fact]
    public void FancyZonesEnabledAndShiftDragFalse_ReturnsVisualInterferenceOnly()
    {
        var env = new FakePowerToysEnvironment { Running = true };
        env.Files[env.GetPowerToysSettingsPath()] = """{ "enabled": { "FancyZones": true } }""";
        env.Files[env.GetFancyZonesSettingsPath()] = """{ "properties": { "fancyzones_shiftDrag": { "value": false } } }""";

        var res = new PowerToysDetector(env).Detect();
        Assert.Equal(PowerToysConflictStatus.VisualInterferenceOnly, res.Status);
    }

    [Fact]
    public void CorruptedJsonWhileRunning_ReturnsPotentialConflictFallback()
    {
        var env = new FakePowerToysEnvironment { Running = true };
        env.Files[env.GetPowerToysSettingsPath()] = "{ broken json";

        var res = new PowerToysDetector(env).Detect();
        Assert.Equal(PowerToysConflictStatus.PotentialConflictFallback, res.Status);
    }
}
