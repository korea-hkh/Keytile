using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Keytile.App.Models;

namespace Keytile.App.Services;

public enum ConfigLoadStatus
{
    LoadedExisting,
    CreatedDefault,
    CorruptedWithBackupAvailable,
    CorruptedNoBackup
}

public sealed record ConfigLoadResult(
    ConfigLoadStatus Status,
    AppConfig Config,
    string? CorruptedBackupPath = null,
    string? RecoverableBackupPath = null,
    AppConfig? RecoverableBackupConfig = null,
    IReadOnlyList<string>? ValidationWarnings = null);

/// <summary>
/// Manages %AppData%\Keytile\config.json with:
/// - Atomic writes (.tmp + FileStream.Flush(true) + File.Replace -> config.bak.latest.json)
/// - 3-generation long-term snapshots (config.snapshot.1~3.json) rotated once on valid session load
///   OR after >= 10 minutes AND content SHA-256 hash change
/// - Debounced async persistence + synchronous shutdown flush (App.OnExit / WM_ENDSESSION)
/// - Corruption quarantine (config.corrupted.yyyyMMdd-HHmmss.json) and ordered backup discovery
/// </summary>
public sealed class ConfigService : IDisposable
{
    public const int SnapshotGenerations = 3;
    public static readonly TimeSpan SnapshotMinInterval = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan DefaultDebounceInterval = TimeSpan.FromMilliseconds(300);

    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _configDir;
    private readonly IClock _clock;
    private readonly ConfigMigrationRunner _migrationRunner;
    private readonly DiagnosticsService? _diagnostics;
    private readonly TimeSpan _debounceInterval;

    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly object _debounceGate = new();
    private CancellationTokenSource? _debounceCts;
    private AppConfig? _pendingConfig;
    private string? _lastSnapshotHash;
    private DateTimeOffset? _lastSnapshotUtc;
    private bool _disposed;

    public string ConfigDirectory => _configDir;
    public string ConfigFilePath => Path.Combine(_configDir, "config.json");
    public string TempFilePath => Path.Combine(_configDir, "config.json.tmp");
    public string LatestBackupPath => Path.Combine(_configDir, "config.bak.latest.json");

    public AppConfig Current { get; private set; } = AppConfig.CreateDefault();

    public event Action? ConfigSaved;

    public ConfigService(
        string? configDirectory = null,
        IClock? clock = null,
        IEnumerable<IConfigMigration>? migrations = null,
        DiagnosticsService? diagnostics = null,
        TimeSpan? debounceInterval = null)
    {
        _configDir = configDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Keytile");
        _clock = clock ?? SystemClock.Instance;
        var effectiveMigrations = new List<IConfigMigration>
        {
            new ConfigMigrationV1ToV2(),
            new ConfigMigrationV2ToV3()
        };
        if (migrations is not null)
            effectiveMigrations.AddRange(migrations);
        _migrationRunner = new ConfigMigrationRunner(effectiveMigrations);
        _diagnostics = diagnostics;
        _debounceInterval = debounceInterval ?? DefaultDebounceInterval;
    }

    public string GetSnapshotPath(int generation) =>
        Path.Combine(_configDir, $"config.snapshot.{generation}.json");

    /// <summary>
    /// Cold-start synchronous load (permitted exception before UI message loop begins).
    /// </summary>
    public ConfigLoadResult Load()
    {
        Directory.CreateDirectory(_configDir);

        if (!File.Exists(ConfigFilePath))
        {
            var defaultConfig = AppConfig.CreateDefault();
            Current = defaultConfig;
            SaveAtomicInternal(defaultConfig, forceSnapshot: true);
            return new ConfigLoadResult(ConfigLoadStatus.CreatedDefault, Current);
        }

        if (TryReadAndValidateFile(ConfigFilePath, out var loaded, out var warnings, out bool migrated))
        {
            Current = loaded!;
            if (migrated || warnings.Count > 0)
            {
                foreach (var w in warnings)
                    _diagnostics?.Warn("Config", w);
                SaveAtomicInternal(Current, forceSnapshot: true);
            }
            else
            {
                // Valid load once per session: ensure long-term snapshot captures known-good state
                TryWriteSnapshotIfEligible(SerializeConfig(Current), forceSessionSnapshot: true);
            }

            return new ConfigLoadResult(
                ConfigLoadStatus.LoadedExisting,
                Current,
                ValidationWarnings: warnings);
        }

        // Corrupted config.json: preserve original before proposing recovery or reset
        string corruptedPath = QuarantineCorruptedFile();
        _diagnostics?.Warn("Config", $"Quarantined corrupted config to {Path.GetFileName(corruptedPath)}.");

        var backup = FindLatestValidBackup();
        Current = AppConfig.CreateDefault();

        if (backup is not null)
        {
            return new ConfigLoadResult(
                ConfigLoadStatus.CorruptedWithBackupAvailable,
                Current,
                CorruptedBackupPath: corruptedPath,
                RecoverableBackupPath: backup.Value.Path,
                RecoverableBackupConfig: backup.Value.Config);
        }

        return new ConfigLoadResult(
            ConfigLoadStatus.CorruptedNoBackup,
            Current,
            CorruptedBackupPath: corruptedPath);
    }

    public void ApplyAndSaveSync(AppConfig config, bool forceSnapshot = false)
    {
        var report = ConfigValidator.ValidateAndNormalize(config);
        Current = report.NormalizedConfig;
        lock (_debounceGate)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
            _pendingConfig = null;
        }
        SaveAtomicInternal(Current, forceSnapshot);
    }

    /// <summary>
    /// Exports the current configuration cleanly to a user-selected JSON path.
    /// </summary>
    public void ExportToFile(string destinationPath)
    {
        FlushSync();
        string json = SerializeConfig(Current);
        File.WriteAllText(destinationPath, json, Encoding.UTF8);
    }

    /// <summary>
    /// Imports, migrates, and semantically validates an external JSON configuration file
    /// without altering the user's current OS StartupMode.
    /// </summary>
    public (bool Success, AppConfig? ImportedConfig, IReadOnlyList<string> Warnings, string? ErrorMessage) TryImportFromFile(string sourcePath)
    {
        if (!File.Exists(sourcePath))
            return (false, null, [], "선택한 설정 파일을 찾을 수 없습니다.");

        if (!TryReadAndValidateFile(sourcePath, out var loaded, out var warnings, out _))
            return (false, null, [], "올바른 Keytile 설정 파일(JSON)이 아닙니다.");

        // Preserve machine-specific startup registration mode
        loaded!.General.StartupMode = Current.General.StartupMode;
        return (true, loaded, warnings, null);
    }

    /// <summary>
    /// Schedules a debounced background atomic save (never blocks UI thread).
    /// </summary>
    public void RequestSave(AppConfig? config = null)
    {
        if (config is not null)
            Current = config;

        var snapshot = Current.DeepClone();
        CancellationToken token;

        lock (_debounceGate)
        {
            _pendingConfig = snapshot;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            token = _debounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_debounceInterval, token).ConfigureAwait(false);
                AppConfig? toSave;
                lock (_debounceGate)
                {
                    if (token.IsCancellationRequested || _pendingConfig is null)
                        return;
                    toSave = _pendingConfig;
                    _pendingConfig = null;
                }

                await _ioLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    SaveAtomicCore(toSave, forceSnapshot: false);
                }
                finally
                {
                    _ioLock.Release();
                }

                ConfigSaved?.Invoke();
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer change or FlushSync.
            }
            catch (Exception ex)
            {
                _diagnostics?.Error("Config", "Debounced save failed.", ex);
            }
        });
    }

    /// <summary>
    /// Synchronous flush for App.OnExit / WM_QUERYENDSESSION / WM_ENDSESSION.
    /// Guarantees zero lost edits even if debounce timer has not fired.
    /// </summary>
    public void FlushSync()
    {
        AppConfig? toSave;
        lock (_debounceGate)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
            toSave = _pendingConfig;
            _pendingConfig = null;
        }

        if (toSave is null)
            return;

        SaveAtomicInternal(toSave, forceSnapshot: false);
    }

    private void SaveAtomicInternal(AppConfig config, bool forceSnapshot)
    {
        _ioLock.Wait();
        try
        {
            SaveAtomicCore(config, forceSnapshot);
        }
        finally
        {
            _ioLock.Release();
        }
        ConfigSaved?.Invoke();
    }

    private void SaveAtomicCore(AppConfig config, bool forceSnapshot)
    {
        Directory.CreateDirectory(_configDir);
        string json = SerializeConfig(config);
        byte[] bytes = Encoding.UTF8.GetBytes(json);

        // Write to temporary file with hard flush to disk
        using (var fs = new FileStream(TempFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }

        if (File.Exists(ConfigFilePath))
        {
            File.Replace(TempFilePath, ConfigFilePath, LatestBackupPath, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(TempFilePath, ConfigFilePath, overwrite: true);
        }

        TryWriteSnapshotIfEligible(json, forceSessionSnapshot: forceSnapshot);
    }

    private void TryWriteSnapshotIfEligible(string json, bool forceSessionSnapshot)
    {
        string hash = ComputeSha256(json);
        var now = _clock.UtcNow;

        bool firstInSession = _lastSnapshotUtc is null;
        bool hashChanged = !string.Equals(hash, _lastSnapshotHash, StringComparison.Ordinal);
        bool intervalElapsed = _lastSnapshotUtc.HasValue && (now - _lastSnapshotUtc.Value) >= SnapshotMinInterval;

        if (!forceSessionSnapshot && !firstInSession)
        {
            if (!hashChanged || !intervalElapsed)
                return;
        }
        else if (!hashChanged && File.Exists(GetSnapshotPath(1)))
        {
            // Even on session start, avoid pushing duplicate identical snapshot into all 3 slots
            _lastSnapshotHash = hash;
            _lastSnapshotUtc = now;
            return;
        }

        try
        {
            // Rotate snapshot.2 -> snapshot.3, snapshot.1 -> snapshot.2, current -> snapshot.1
            for (int gen = SnapshotGenerations; gen >= 2; gen--)
            {
                string src = GetSnapshotPath(gen - 1);
                string dst = GetSnapshotPath(gen);
                if (File.Exists(src))
                    File.Copy(src, dst, overwrite: true);
            }

            string snap1Tmp = GetSnapshotPath(1) + ".tmp";
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var fs = new FileStream(snap1Tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(snap1Tmp, GetSnapshotPath(1), overwrite: true);

            _lastSnapshotHash = hash;
            _lastSnapshotUtc = now;
        }
        catch (Exception ex)
        {
            _diagnostics?.Warn("Config", $"Snapshot rotation skipped: {ex.Message}");
        }
    }

    private string QuarantineCorruptedFile()
    {
        string timestamp = _clock.UtcNow.LocalDateTime.ToString("yyyyMMdd-HHmmss");
        string target = Path.Combine(_configDir, $"config.corrupted.{timestamp}.json");
        int suffix = 1;
        while (File.Exists(target))
        {
            target = Path.Combine(_configDir, $"config.corrupted.{timestamp}-{suffix++}.json");
        }

        File.Copy(ConfigFilePath, target, overwrite: false);
        return target;
    }

    private (string Path, AppConfig Config)? FindLatestValidBackup()
    {
        var candidates = new List<string> { LatestBackupPath };
        for (int gen = 1; gen <= SnapshotGenerations; gen++)
            candidates.Add(GetSnapshotPath(gen));

        foreach (string path in candidates)
        {
            if (!File.Exists(path)) continue;
            if (TryReadAndValidateFile(path, out var cfg, out _, out _))
                return (path, cfg!);
        }

        return null;
    }

    private bool TryReadAndValidateFile(
        string path,
        out AppConfig? config,
        out IReadOnlyList<string> warnings,
        out bool migrated)
    {
        config = null;
        warnings = [];
        migrated = false;

        try
        {
            string rawText = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(rawText))
                return false;

            var node = JsonNode.Parse(rawText) as JsonObject;
            if (node is null)
                return false;

            var (migratedNode, wasMigrated) = _migrationRunner.ApplyMigrations(node, AppConfig.CurrentSchemaVersion);
            migrated = wasMigrated;

            var deserialized = migratedNode.Deserialize<AppConfig>(SerializerOptions);
            if (deserialized is null)
                return false;

            var report = ConfigValidator.ValidateAndNormalize(deserialized);
            config = report.NormalizedConfig;
            warnings = report.Warnings;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SerializeConfig(AppConfig config) =>
        JsonSerializer.Serialize(config, SerializerOptions);

    private static string ComputeSha256(string content)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(hash);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        FlushSync();
        _ioLock.Dispose();
    }
}
