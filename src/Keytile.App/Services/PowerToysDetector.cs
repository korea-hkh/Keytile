using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Keytile.App.Services;

public enum PowerToysConflictStatus
{
    NoConflict,
    DirectShiftDragConflict,
    VisualInterferenceOnly,
    PotentialConflictFallback
}

public sealed record PowerToysDetectionResult(
    PowerToysConflictStatus Status,
    string Summary);

public interface IPowerToysEnvironment
{
    bool IsPowerToysRunning();
    string GetPowerToysSettingsPath();
    string GetFancyZonesSettingsPath();
    bool FileExists(string path);
    string ReadAllText(string path);
}

public sealed class SystemPowerToysEnvironment : IPowerToysEnvironment
{
    private readonly string _localAppData;

    public SystemPowerToysEnvironment(string? localAppData = null)
    {
        _localAppData = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    public bool IsPowerToysRunning()
    {
        try
        {
            if (Process.GetProcessesByName("PowerToys").Length > 0)
                return true;
            if (Process.GetProcessesByName("PowerToys.FancyZones").Length > 0)
                return true;
        }
        catch
        {
            // Ignore process inspection failure.
        }
        return false;
    }

    public string GetPowerToysSettingsPath() =>
        Path.Combine(_localAppData, "Microsoft", "PowerToys", "settings.json");

    public string GetFancyZonesSettingsPath() =>
        Path.Combine(_localAppData, "Microsoft", "PowerToys", "FancyZones", "settings.json");

    public bool FileExists(string path) => File.Exists(path);
    public string ReadAllText(string path) => File.ReadAllText(path);
}

/// <summary>
/// On-demand detector (runs once on startup & once when Snap toggle is turned ON).
/// Distinguishes FancyZones disabled, shiftDrag=true direct conflict, and shiftDrag=false visual interference.
/// </summary>
public sealed class PowerToysDetector
{
    private readonly IPowerToysEnvironment _env;

    public PowerToysDetector(IPowerToysEnvironment? env = null)
    {
        _env = env ?? new SystemPowerToysEnvironment();
    }

    public PowerToysDetectionResult Detect()
    {
        if (!_env.IsPowerToysRunning())
        {
            return new PowerToysDetectionResult(
                PowerToysConflictStatus.NoConflict,
                "PowerToys가 실행 중이지 않습니다.");
        }

        string mainSettingsPath = _env.GetPowerToysSettingsPath();
        if (!_env.FileExists(mainSettingsPath))
        {
            return new PowerToysDetectionResult(
                PowerToysConflictStatus.PotentialConflictFallback,
                "PowerToys가 실행 중이지만 설정 파일을 확인할 수 없습니다. FancyZones 스냅과 겹칠 수 있습니다.");
        }

        try
        {
            using var mainDoc = JsonDocument.Parse(_env.ReadAllText(mainSettingsPath));
            if (mainDoc.RootElement.TryGetProperty("enabled", out var enabledObj) &&
                enabledObj.ValueKind == JsonValueKind.Object &&
                enabledObj.TryGetProperty("FancyZones", out var fzEnabled))
            {
                if (fzEnabled.ValueKind == JsonValueKind.False)
                {
                    return new PowerToysDetectionResult(
                        PowerToysConflictStatus.NoConflict,
                        "PowerToys가 실행 중이지만 FancyZones가 꺼져 있습니다.");
                }
            }
            else
            {
                return new PowerToysDetectionResult(
                    PowerToysConflictStatus.PotentialConflictFallback,
                    "PowerToys 설정에서 FancyZones 활성 상태를 확인할 수 없습니다.");
            }
        }
        catch
        {
            return new PowerToysDetectionResult(
                PowerToysConflictStatus.PotentialConflictFallback,
                "PowerToys 설정 파일 형식을 읽을 수 없어 FancyZones 충돌 가능성이 있습니다.");
        }

        // FancyZones is enabled: inspect fancyzones_shiftDrag
        string fzSettingsPath = _env.GetFancyZonesSettingsPath();
        if (!_env.FileExists(fzSettingsPath))
        {
            // FancyZones default is shiftDrag=true
            return new PowerToysDetectionResult(
                PowerToysConflictStatus.DirectShiftDragConflict,
                "PowerToys FancyZones가 켜져 있어 Shift+드래그 스냅이 충돌할 수 있습니다.");
        }

        try
        {
            using var fzDoc = JsonDocument.Parse(_env.ReadAllText(fzSettingsPath));
            if (fzDoc.RootElement.TryGetProperty("properties", out var props) &&
                props.ValueKind == JsonValueKind.Object &&
                props.TryGetProperty("fancyzones_shiftDrag", out var shiftProp) &&
                shiftProp.ValueKind == JsonValueKind.Object &&
                shiftProp.TryGetProperty("value", out var val))
            {
                if (val.ValueKind == JsonValueKind.True)
                {
                    return new PowerToysDetectionResult(
                        PowerToysConflictStatus.DirectShiftDragConflict,
                        "PowerToys FancyZones의 'Shift+드래그 스냅'이 켜져 있어 Keytile 스냅 기능과 충돌합니다.");
                }
                if (val.ValueKind == JsonValueKind.False)
                {
                    return new PowerToysDetectionResult(
                        PowerToysConflictStatus.VisualInterferenceOnly,
                        "PowerToys FancyZones가 Shift 없이 자동 스냅 모드로 켜져 있어 드래그 시 시각적 간섭이 있을 수 있습니다.");
                }
            }

            return new PowerToysDetectionResult(
                PowerToysConflictStatus.PotentialConflictFallback,
                "PowerToys FancyZones 세부 옵션을 확인할 수 없어 스냅 충돌 가능성이 있습니다.");
        }
        catch
        {
            return new PowerToysDetectionResult(
                PowerToysConflictStatus.PotentialConflictFallback,
                "PowerToys FancyZones 설정 파싱에 실패해 스냅 충돌 가능성이 있습니다.");
        }
    }
}
