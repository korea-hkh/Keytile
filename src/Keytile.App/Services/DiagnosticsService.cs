using System.IO;
using System.Text;

namespace Keytile.App.Services;

/// <summary>
/// Lightweight local rolling file logger (%LocalAppData%\Keytile\logs\keytile-yyyyMMdd.log).
/// Privacy rule: NEVER logs window titles or user keystroke contents.
/// </summary>
public sealed class DiagnosticsService
{
    public const int MaxFiles = 5;
    public const long MaxFileSizeBytes = 2 * 1024 * 1024; // 2MB

    private readonly string _logDirectory;
    private readonly object _sync = new();

    public string LogDirectory => _logDirectory;

    public DiagnosticsService(string? logDirectory = null)
    {
        _logDirectory = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Keytile",
            "logs");
    }

    public void Info(string category, string message) => Write("INFO", category, message);
    public void Warn(string category, string message) => Write("WARN", category, message);
    public void Error(string category, string message, Exception? ex = null)
    {
        var detail = ex is null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", category, detail);
    }

    private void Write(string level, string category, string message)
    {
        try
        {
            lock (_sync)
            {
                Directory.CreateDirectory(_logDirectory);
                string fileName = $"keytile-{DateTime.Now:yyyyMMdd}.log";
                string filePath = Path.Combine(_logDirectory, fileName);

                if (File.Exists(filePath))
                {
                    var fi = new FileInfo(filePath);
                    if (fi.Length >= MaxFileSizeBytes)
                    {
                        string rotated = Path.Combine(
                            _logDirectory,
                            $"keytile-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                        File.Move(filePath, rotated, overwrite: true);
                        PruneOldLogs();
                    }
                }

                string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{category}] {message}{Environment.NewLine}";
                File.AppendAllText(filePath, line, Encoding.UTF8);
                PruneOldLogs();
            }
        }
        catch
        {
            // Logging must never crash the application.
        }
    }

    private void PruneOldLogs()
    {
        try
        {
            var files = new DirectoryInfo(_logDirectory)
                .GetFiles("keytile-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            for (int i = MaxFiles; i < files.Count; i++)
            {
                try { files[i].Delete(); } catch { }
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}
