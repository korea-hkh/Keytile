using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Keytile.App.Native;

namespace Keytile.App.Services;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    NoReleasePublished,
    RateLimited,
    NetworkError
}

public sealed record UpdateAssetInfo(
    string FileName,
    string DownloadUrl,
    long SizeBytes);

public sealed record UpdateReleaseInfo(
    string TagName,
    Version Version,
    string VersionText,
    string Title,
    string ReleaseNotes,
    string HtmlUrl,
    DateTimeOffset? PublishedAt,
    UpdateAssetInfo? InstallerAsset,
    UpdateAssetInfo? PortableZipAsset,
    UpdateAssetInfo? ChecksumsAsset);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    Version CurrentVersion,
    UpdateReleaseInfo? LatestRelease,
    string Message);

public sealed record UpdateDownloadProgress(
    long BytesReceived,
    long? TotalBytes,
    double Percentage,
    string StatusMessage);

public sealed record UpdateDownloadResult(
    bool Success,
    bool IsInstallerPackage,
    string? DownloadedFilePath,
    string? ExpectedSha256,
    string? ActualSha256,
    bool WasCancelled,
    string? ErrorMessage);

public sealed record UpdateApplyResult(
    bool Launched,
    bool WasUserCancelled,
    string? ErrorMessage);

/// <summary>
/// Checks GitHub Releases for newer Keytile versions, downloads the matching
/// x64 installer or portable ZIP with strict HTTPS GitHub domain pinning,
/// verifies SHA-256 integrity against SHA256SUMS.txt, and prepares safe handoff.
/// Zero external NuGet dependencies (HttpClient + System.Text.Json + SHA256).
/// </summary>
public sealed class UpdateService : IDisposable
{
    public const string RepositoryOwner = "korea-hkh";
    public const string RepositoryName = "Keytile";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepositoryOwner}/{RepositoryName}/releases";

    private const int MaxRedirects = 5;
    private const long MaxChecksumsFileBytes = 64 * 1024;

    private static readonly string[] AllowedExactHosts =
    [
        "github.com",
        "api.github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    ];

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<Version> _currentVersionProvider;
    private readonly string _stagingRoot;
    private readonly DiagnosticsService? _diagnostics;
    private bool _disposed;

    public UpdateService(
        HttpMessageHandler? messageHandler = null,
        Func<Version>? currentVersionProvider = null,
        string? stagingRoot = null,
        DiagnosticsService? diagnostics = null)
    {
        _currentVersionProvider = currentVersionProvider ?? GetCurrentAppVersion;
        _stagingRoot = string.IsNullOrWhiteSpace(stagingRoot)
            ? Path.Combine(Path.GetTempPath(), "KeytileUpdate")
            : stagingRoot;
        _diagnostics = diagnostics;

        if (messageHandler is not null)
        {
            _httpClient = new HttpClient(messageHandler, disposeHandler: false);
            _ownsHttpClient = true;
        }
        else
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            _httpClient = new HttpClient(handler, disposeHandler: true);
            _ownsHttpClient = true;
        }

        _httpClient.Timeout = TimeSpan.FromMinutes(10);
        var ver = _currentVersionProvider();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("Keytile", FormatVersion(ver)));
        _httpClient.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _httpClient.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    public Version CurrentVersion => _currentVersionProvider();

    public static Version GetCurrentAppVersion()
    {
        var v = typeof(UpdateService).Assembly.GetName().Version;
        if (v is null)
            return new Version(1, 3, 0);
        return new Version(Math.Max(0, v.Major), Math.Max(0, v.Minor), Math.Max(0, v.Build));
    }

    public static string FormatVersion(Version v) =>
        $"{Math.Max(0, v.Major)}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}";

    /// <summary>
    /// Parses SemVer tags like "v1.3.1", "1.4.0", "v1.4.0-beta.1".
    /// </summary>
    public static bool TryParseSemVer(string? tag, out Version version, out bool isPrerelease)
    {
        version = new Version(0, 0, 0);
        isPrerelease = false;

        if (string.IsNullOrWhiteSpace(tag))
            return false;

        string s = tag.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
            s = s[..plusIdx];

        int dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            isPrerelease = true;
            s = s[..dashIdx];
        }

        string[] parts = s.Split('.');
        if (parts.Length is < 2 or > 4)
            return false;

        if (!int.TryParse(parts[0], out int major) || major < 0 ||
            !int.TryParse(parts[1], out int minor) || minor < 0)
            return false;

        int patch = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0))
            return false;

        version = new Version(major, minor, patch);
        return true;
    }

    public static int CompareVersions(Version a, Version b)
    {
        int c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        if (c != 0) return c;
        return Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
    }

    /// <summary>
    /// Restricts all update API and asset download URLs to HTTPS on official GitHub hosts only.
    /// </summary>
    public static bool IsAllowedGitHubUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        string host = uri.Host;
        foreach (string allowed in AllowedExactHosts)
        {
            if (string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Parses a standard SHA256SUMS.txt file ("&lt;64-hex&gt;  &lt;filename&gt;" or "&lt;64-hex&gt; *&lt;filename&gt;").
    /// </summary>
    public static Dictionary<string, string> ParseSha256Sums(string content)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(content))
            return map;

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
                continue;

            int sepIdx = trimmed.IndexOfAny([' ', '\t']);
            if (sepIdx != 64)
                continue;

            string hash = trimmed[..64].Trim().ToLowerInvariant();
            if (!IsValidSha256Hex(hash))
                continue;

            string filePart = trimmed[sepIdx..].Trim();
            if (filePart.StartsWith('*'))
                filePart = filePart[1..].Trim();

            string fileName = Path.GetFileName(filePart);
            if (!string.IsNullOrEmpty(fileName))
                map[fileName] = hash;
        }

        return map;
    }

    private static bool IsValidSha256Hex(string s)
    {
        if (s.Length != 64) return false;
        foreach (char c in s)
        {
            bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!hex) return false;
        }
        return true;
    }

    public static UpdateReleaseInfo? ParseReleaseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        if (root.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == JsonValueKind.True)
            return null;

        bool ghPrerelease = root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;
        string tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() ?? string.Empty : string.Empty;
        if (!TryParseSemVer(tagName, out var version, out bool tagPrerelease))
            return null;

        if (ghPrerelease || tagPrerelease)
            return null;

        string title = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? tagName : tagName;
        if (string.IsNullOrWhiteSpace(title))
            title = tagName;

        string body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() ?? string.Empty : string.Empty;
        string htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() ?? ReleasesPageUrl : ReleasesPageUrl;
        if (!IsAllowedGitHubUrl(htmlUrl))
            htmlUrl = ReleasesPageUrl;

        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("published_at", out var pubProp) &&
            pubProp.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(pubProp.GetString(), out var parsedDate))
        {
            publishedAt = parsedDate;
        }

        UpdateAssetInfo? installerAsset = null;
        UpdateAssetInfo? portableZipAsset = null;
        UpdateAssetInfo? checksumsAsset = null;

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var assetEl in assetsProp.EnumerateArray())
            {
                string? name = assetEl.TryGetProperty("name", out var n) ? n.GetString() : null;
                string? dlUrl = assetEl.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                long size = assetEl.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz) ? sz : 0;

                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dlUrl) || !IsAllowedGitHubUrl(dlUrl))
                    continue;

                var info = new UpdateAssetInfo(name, dlUrl, size);

                if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                {
                    checksumsAsset = info;
                }
                else if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                         name.Contains("Setup", StringComparison.OrdinalIgnoreCase) &&
                         name.Contains("x64", StringComparison.OrdinalIgnoreCase))
                {
                    installerAsset ??= info;
                }
                else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                         name.Contains("win-x64", StringComparison.OrdinalIgnoreCase))
                {
                    // Prefer self-contained ZIP over framework-dependent ZIP if both are attached
                    if (portableZipAsset is null ||
                        name.Contains("self-contained", StringComparison.OrdinalIgnoreCase))
                    {
                        portableZipAsset = info;
                    }
                }
            }
        }

        return new UpdateReleaseInfo(
            TagName: tagName,
            Version: version,
            VersionText: FormatVersion(version),
            Title: title,
            ReleaseNotes: body.Trim(),
            HtmlUrl: htmlUrl,
            PublishedAt: publishedAt,
            InstallerAsset: installerAsset,
            PortableZipAsset: portableZipAsset,
            ChecksumsAsset: checksumsAsset);
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        Version current = _currentVersionProvider();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

            using var response = await SendGetFollowingSafeRedirectsAsync(LatestReleaseApiUrl, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NoReleasePublished,
                    current,
                    null,
                    $"게시된 GitHub 릴리스가 아직 없습니다. (현재 v{FormatVersion(current)})");
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or (HttpStatusCode)429)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.RateLimited,
                    current,
                    null,
                    "GitHub API 요청 한도에 도달했습니다. 잠시 후 다시 확인해 주세요.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.NetworkError,
                    current,
                    null,
                    $"업데이트 서버 응답 오류 (HTTP {(int)response.StatusCode})");
            }

            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            var release = ParseReleaseJson(json);
            if (release is null)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.UpToDate,
                    current,
                    null,
                    $"최신 버전(v{FormatVersion(current)})을 사용 중입니다.");
            }

            if (CompareVersions(release.Version, current) > 0)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.UpdateAvailable,
                    current,
                    release,
                    $"새 버전 v{release.VersionText} 업데이트가 있습니다.");
            }

            return new UpdateCheckResult(
                UpdateCheckStatus.UpToDate,
                current,
                release,
                $"최신 버전(v{FormatVersion(current)})을 사용 중입니다.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _diagnostics?.Warn("Update", $"CheckForUpdate failed: {ex.Message}");
            return new UpdateCheckResult(
                UpdateCheckStatus.NetworkError,
                current,
                null,
                "네트워크 연결을 확인한 뒤 다시 시도해 주세요.");
        }
    }

    /// <summary>
    /// Downloads the installer (.exe) or portable (.zip) asset and verifies its SHA-256 checksum
    /// against the release's SHA256SUMS.txt asset. Fails closed on missing or mismatched checksums.
    /// </summary>
    public async Task<UpdateDownloadResult> DownloadAndVerifyAsync(
        UpdateReleaseInfo release,
        bool preferInstaller,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        bool useInstaller = preferInstaller;
        UpdateAssetInfo? targetAsset = useInstaller ? release.InstallerAsset : release.PortableZipAsset;

        // If preferred asset is missing but installer exists for non-protected path, fall back safely?
        // Only fall back from portable -> installer if user explicitly has no ZIP; never fall back installer -> ZIP inside Program Files!
        if (targetAsset is null && !preferInstaller && release.InstallerAsset is not null)
        {
            useInstaller = true;
            targetAsset = release.InstallerAsset;
        }

        if (targetAsset is null)
        {
            return new UpdateDownloadResult(
                false,
                useInstaller,
                null,
                null,
                null,
                false,
                "이번 릴리스에 자동 설치용 파일이 첨부되어 있지 않습니다. 릴리스 페이지에서 직접 내려받아 주세요.");
        }

        if (release.ChecksumsAsset is null)
        {
            return new UpdateDownloadResult(
                false,
                useInstaller,
                null,
                null,
                null,
                false,
                "릴리스에 SHA256SUMS.txt 무결성 파일이 없어 자동 실행을 중단했습니다. 릴리스 페이지에서 확인해 주세요.");
        }

        string safeFileName = Path.GetFileName(targetAsset.FileName);
        if (string.IsNullOrWhiteSpace(safeFileName))
        {
            return new UpdateDownloadResult(false, useInstaller, null, null, null, false, "잘못된 다운로드 파일명입니다.");
        }

        string versionDir = Path.Combine(_stagingRoot, $"v{release.VersionText}");
        string finalPath = Path.Combine(versionDir, safeFileName);
        string partPath = finalPath + ".part";

        try
        {
            Directory.CreateDirectory(versionDir);

            // 1. Fetch and parse SHA256SUMS.txt first
            progress?.Report(new UpdateDownloadProgress(0, null, 0, "무결성 정보(SHA256SUMS.txt) 확인 중..."));

            string checksumsContent;
            using (var sumResponse = await SendGetFollowingSafeRedirectsAsync(
                       release.ChecksumsAsset.DownloadUrl,
                       HttpCompletionOption.ResponseContentRead,
                       ct).ConfigureAwait(false))
            {
                if (!sumResponse.IsSuccessStatusCode)
                {
                    return new UpdateDownloadResult(
                        false, useInstaller, null, null, null, false,
                        $"SHA256SUMS.txt 다운로드 실패 (HTTP {(int)sumResponse.StatusCode})");
                }

                byte[] sumBytes = await sumResponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (sumBytes.Length > MaxChecksumsFileBytes)
                {
                    return new UpdateDownloadResult(
                        false, useInstaller, null, null, null, false,
                        "SHA256SUMS.txt 크기가 비정상적으로 큽니다.");
                }

                checksumsContent = Encoding.UTF8.GetString(sumBytes);
            }

            var checksumMap = ParseSha256Sums(checksumsContent);
            if (!checksumMap.TryGetValue(safeFileName, out string? expectedSha256))
            {
                return new UpdateDownloadResult(
                    false, useInstaller, null, null, null, false,
                    $"SHA256SUMS.txt에 '{safeFileName}' 해시 항목이 없어 보안상 업데이트를 중단했습니다.");
            }

            // 2. Download target asset with progress
            if (File.Exists(partPath)) File.Delete(partPath);
            if (File.Exists(finalPath)) File.Delete(finalPath);

            using (var assetResponse = await SendGetFollowingSafeRedirectsAsync(
                       targetAsset.DownloadUrl,
                       HttpCompletionOption.ResponseHeadersRead,
                       ct).ConfigureAwait(false))
            {
                if (!assetResponse.IsSuccessStatusCode)
                {
                    return new UpdateDownloadResult(
                        false, useInstaller, null, expectedSha256, null, false,
                        $"업데이트 파일 다운로드 실패 (HTTP {(int)assetResponse.StatusCode})");
                }

                long? totalBytes = assetResponse.Content.Headers.ContentLength ?? (targetAsset.SizeBytes > 0 ? targetAsset.SizeBytes : null);
                await using var netStream = await assetResponse.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                byte[] buffer = new byte[81920];
                long received = 0;
                long lastReportTick = 0;

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;

                    long now = Environment.TickCount64;
                    if (now - lastReportTick >= 80 || (totalBytes.HasValue && received >= totalBytes.Value))
                    {
                        lastReportTick = now;
                        double pct = totalBytes.HasValue && totalBytes.Value > 0
                            ? Math.Clamp(received * 100.0 / totalBytes.Value, 0, 100)
                            : 0;
                        string status = totalBytes.HasValue
                            ? $"다운로드 중... {received / (1024.0 * 1024.0):0.0} / {totalBytes.Value / (1024.0 * 1024.0):0.0} MB ({pct:0}%)"
                            : $"다운로드 중... {received / (1024.0 * 1024.0):0.0} MB";
                        progress?.Report(new UpdateDownloadProgress(received, totalBytes, pct, status));
                    }
                }
            }

            // 3. Compute & verify SHA-256
            progress?.Report(new UpdateDownloadProgress(0, null, 100, "SHA-256 무결성 검증 중..."));
            string actualSha256 = await ComputeFileSha256HexAsync(partPath, ct).ConfigureAwait(false);

            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(actualSha256),
                    Encoding.ASCII.GetBytes(expectedSha256)))
            {
                TryDeleteFile(partPath);
                _diagnostics?.Error("Update", $"SHA-256 mismatch for {safeFileName}. expected={expectedSha256}, actual={actualSha256}");
                return new UpdateDownloadResult(
                    false,
                    useInstaller,
                    null,
                    expectedSha256,
                    actualSha256,
                    false,
                    "SHA-256 무결성 검증에 실패했습니다. 파일이 손상되었거나 변조되어 업데이트를 중단했습니다.");
            }

            File.Move(partPath, finalPath, overwrite: true);
            progress?.Report(new UpdateDownloadProgress(0, null, 100, "검증 완료! 업데이트를 시작합니다..."));

            return new UpdateDownloadResult(
                true,
                useInstaller,
                finalPath,
                expectedSha256,
                actualSha256,
                false,
                null);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(partPath);
            return new UpdateDownloadResult(false, useInstaller, null, null, null, WasCancelled: true, "업데이트 다운로드가 취소되었습니다.");
        }
        catch (Exception ex)
        {
            TryDeleteFile(partPath);
            _diagnostics?.Error("Update", "DownloadAndVerifyAsync failed.", ex);
            return new UpdateDownloadResult(false, useInstaller, null, null, null, false, $"업데이트 다운로드 오류: {ex.Message}");
        }
    }

    public static async Task<string> ComputeFileSha256HexAsync(string filePath, CancellationToken ct = default)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Extracts a portable ZIP safely with strict Zip-Slip path traversal prevention.
    /// </summary>
    public static string ExtractPortableZipSafely(string zipPath, string extractDir)
    {
        if (Directory.Exists(extractDir))
            Directory.Delete(extractDir, recursive: true);

        Directory.CreateDirectory(extractDir);
        string fullRoot = Path.GetFullPath(extractDir);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
            fullRoot += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            string destinationPath = Path.GetFullPath(Path.Combine(fullRoot, entry.FullName));
            if (!destinationPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Zip-Slip 경로 이탈 항목이 감지되었습니다: {entry.FullName}");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destinationPath);
            }
            else
            {
                string? dir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                entry.ExtractToFile(destinationPath, overwrite: true);
            }
        }

        string exeCandidate = Path.Combine(extractDir, "Keytile.exe");
        if (!File.Exists(exeCandidate))
            throw new InvalidDataException("압축 파일 내에 Keytile.exe가 존재하지 않습니다.");

        return extractDir;
    }

    /// <summary>
    /// Launches the verified Inno Setup installer in silent auto-update mode with /KEYTILE_RELAUNCH.
    /// </summary>
    public static UpdateApplyResult LaunchVerifiedInstaller(string installerPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/SILENT /CLOSEAPPLICATIONS /NORESTART /KEYTILE_RELAUNCH",
                UseShellExecute = true
            };

            using var proc = Process.Start(psi);
            if (proc is null)
                return new UpdateApplyResult(false, false, "업데이트 설치 프로그램을 시작할 수 없었습니다.");

            return new UpdateApplyResult(true, false, null);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == NativeConstants.ERROR_CANCELLED)
        {
            return new UpdateApplyResult(false, WasUserCancelled: true, "관리자 권한 승인이 취소되었습니다.");
        }
        catch (Exception ex)
        {
            return new UpdateApplyResult(false, false, ex.Message);
        }
    }

    /// <summary>
    /// Extracts the verified portable ZIP and spawns a detached PowerShell swap script
    /// that waits for the current PID to exit, copies files into the portable directory,
    /// relaunches Keytile.exe, and removes temporary staging files.
    /// </summary>
    public UpdateApplyResult LaunchPortableZipUpdater(string zipPath, string currentAppDirectory, int currentPid)
    {
        try
        {
            string stagingDir = Path.GetDirectoryName(zipPath) ?? _stagingRoot;
            string extractDir = Path.Combine(stagingDir, "extracted");
            ExtractPortableZipSafely(zipPath, extractDir);

            string scriptPath = Path.Combine(stagingDir, "apply-portable-update.ps1");
            const string scriptContent = """
                param(
                    [int]$TargetPid,
                    [string]$SourceDir,
                    [string]$DestDir,
                    [string]$StagingDir
                )
                $ErrorActionPreference = 'Stop'
                for ($i = 0; $i -lt 60; $i++) {
                    if (-not (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue)) { break }
                    Start-Sleep -Milliseconds 250
                }
                Copy-Item -Path (Join-Path $SourceDir '*') -Destination $DestDir -Recurse -Force
                $exe = Join-Path $DestDir 'Keytile.exe'
                if (Test-Path $exe) {
                    Start-Process -FilePath $exe -ArgumentList '--show-settings'
                }
                Start-Sleep -Milliseconds 500
                Remove-Item -Path $StagingDir -Recurse -Force -ErrorAction SilentlyContinue
                """;
            File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(psExe))
                psExe = "powershell.exe";

            var psi = new ProcessStartInfo
            {
                FileName = psExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add(currentPid.ToString());
            psi.ArgumentList.Add(extractDir);
            psi.ArgumentList.Add(currentAppDirectory);
            psi.ArgumentList.Add(stagingDir);

            using var proc = Process.Start(psi);
            if (proc is null)
                return new UpdateApplyResult(false, false, "포터블 업데이트 적용 스크립트를 시작할 수 없었습니다.");

            return new UpdateApplyResult(true, false, null);
        }
        catch (Exception ex)
        {
            _diagnostics?.Error("Update", "LaunchPortableZipUpdater failed.", ex);
            return new UpdateApplyResult(false, false, ex.Message);
        }
    }

    public static void OpenReleasesPage(string? url = null)
    {
        string target = IsAllowedGitHubUrl(url) ? url! : ReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore browser launch failures.
        }
    }

    private async Task<HttpResponseMessage> SendGetFollowingSafeRedirectsAsync(
        string url,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        string currentUrl = url;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!IsAllowedGitHubUrl(currentUrl))
                throw new InvalidOperationException($"허용되지 않은 업데이트 URL입니다: {currentUrl}");

            using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            var response = await _httpClient.SendAsync(req, completionOption, ct).ConfigureAwait(false);

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is not null)
            {
                Uri nextUri = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(new Uri(currentUrl), response.Headers.Location);
                response.Dispose();
                currentUrl = nextUri.AbsoluteUri;
                continue;
            }

            return response;
        }

        throw new InvalidOperationException("업데이트 리다이렉트 횟수 제한을 초과했습니다.");
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}
