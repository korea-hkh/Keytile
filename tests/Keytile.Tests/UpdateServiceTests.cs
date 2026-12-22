using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Keytile.App.Models;
using Keytile.App.Services;
using Xunit;

namespace Keytile.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    private readonly string _tempDir;

    public UpdateServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "KeytileUpdateTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Theory]
    [InlineData("v1.3.0", true, 1, 3, 0, false)]
    [InlineData("1.3.1", true, 1, 3, 1, false)]
    [InlineData("V2.10.4", true, 2, 10, 4, false)]
    [InlineData("v1.4.0-beta.1", true, 1, 4, 0, true)]
    [InlineData("v1.4.0+build42", true, 1, 4, 0, false)]
    [InlineData("not-a-version", false, 0, 0, 0, false)]
    [InlineData("", false, 0, 0, 0, false)]
    public void TryParseSemVer_HandlesValidAndInvalidTags(
        string tag, bool expectedOk, int maj, int min, int pat, bool expectedPre)
    {
        bool ok = UpdateService.TryParseSemVer(tag, out var ver, out bool pre);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(new Version(maj, min, pat), ver);
            Assert.Equal(expectedPre, pre);
        }
    }

    [Theory]
    [InlineData("https://api.github.com/repos/korea-hkh/Keytile/releases/latest", true)]
    [InlineData("https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-Setup-v1.3.1-x64.exe", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset-123/file", true)]
    [InlineData("https://release-assets.githubusercontent.com/file", true)]
    [InlineData("http://github.com/korea-hkh/Keytile/releases/download/v1.3.1/setup.exe", false)]
    [InlineData("https://evil-github.com/payload.exe", false)]
    [InlineData("https://example.com/setup.exe", false)]
    [InlineData("file:///C:/Windows/System32/cmd.exe", false)]
    public void IsAllowedGitHubUrl_EnforcesHttpsAndGitHubHostsOnly(string url, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsAllowedGitHubUrl(url));
    }

    [Fact]
    public void ParseSha256Sums_ParsesStandardAndStarFormats()
    {
        string h1 = new string('a', 64);
        string h2 = new string('B', 64);
        string text = $"# comment\n{h1}  Keytile-Setup-v1.3.1-x64.exe\n{h2} *Keytile-v1.3.1-win-x64-self-contained.zip\ninvalid line\n";

        var map = UpdateService.ParseSha256Sums(text);

        Assert.Equal(2, map.Count);
        Assert.Equal(h1, map["Keytile-Setup-v1.3.1-x64.exe"]);
        Assert.Equal(h2.ToLowerInvariant(), map["Keytile-v1.3.1-win-x64-self-contained.zip"]);
    }

    [Fact]
    public async Task CheckForUpdateAsync_DetectsNewerReleaseAndPreferredAssets()
    {
        const string releaseJson = """
            {
              "tag_name": "v1.3.1",
              "name": "Keytile v1.3.1",
              "draft": false,
              "prerelease": false,
              "html_url": "https://github.com/korea-hkh/Keytile/releases/tag/v1.3.1",
              "published_at": "2026-12-23T05:00:00Z",
              "body": "- 자동 업데이트 테스트 릴리스",
              "assets": [
                {
                  "name": "Keytile-Setup-v1.3.1-x64.exe",
                  "size": 45000000,
                  "browser_download_url": "https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-Setup-v1.3.1-x64.exe"
                },
                {
                  "name": "Keytile-v1.3.1-win-x64-framework-dependent.zip",
                  "size": 500000,
                  "browser_download_url": "https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-v1.3.1-win-x64-framework-dependent.zip"
                },
                {
                  "name": "Keytile-v1.3.1-win-x64-self-contained.zip",
                  "size": 63000000,
                  "browser_download_url": "https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-v1.3.1-win-x64-self-contained.zip"
                },
                {
                  "name": "SHA256SUMS.txt",
                  "size": 210,
                  "browser_download_url": "https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/SHA256SUMS.txt"
                }
              ]
            }
            """;

        using var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
        });
        using var svc = new UpdateService(handler, () => new Version(1, 3, 0), _tempDir);

        var res = await svc.CheckForUpdateAsync();

        Assert.Equal(UpdateCheckStatus.UpdateAvailable, res.Status);
        Assert.NotNull(res.LatestRelease);
        Assert.Equal("1.3.1", res.LatestRelease!.VersionText);
        Assert.Equal("Keytile-Setup-v1.3.1-x64.exe", res.LatestRelease.InstallerAsset?.FileName);
        Assert.Equal("Keytile-v1.3.1-win-x64-self-contained.zip", res.LatestRelease.PortableZipAsset?.FileName);
        Assert.Equal("SHA256SUMS.txt", res.LatestRelease.ChecksumsAsset?.FileName);
    }

    [Fact]
    public async Task CheckForUpdateAsync_HandlesUpToDateAnd404AndRateLimit()
    {
        using var h404 = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var svc404 = new UpdateService(h404, () => new Version(1, 3, 0), _tempDir);
        Assert.Equal(UpdateCheckStatus.NoReleasePublished, (await svc404.CheckForUpdateAsync()).Status);

        using var h403 = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var svc403 = new UpdateService(h403, () => new Version(1, 3, 0), _tempDir);
        Assert.Equal(UpdateCheckStatus.RateLimited, (await svc403.CheckForUpdateAsync()).Status);

        using var hSame = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"tag_name":"v1.3.0","draft":false,"prerelease":false,"assets":[]}""", Encoding.UTF8, "application/json")
        });
        using var svcSame = new UpdateService(hSame, () => new Version(1, 3, 0), _tempDir);
        Assert.Equal(UpdateCheckStatus.UpToDate, (await svcSame.CheckForUpdateAsync()).Status);
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_FollowsSafeGitHubRedirectAndVerifiesSha256()
    {
        byte[] payload = Encoding.UTF8.GetBytes("mock-keytile-installer-binary-content-v1.3.1");
        string expectedHash = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        string sumsBody = $"{expectedHash}  Keytile-Setup-v1.3.1-x64.exe\n";

        var release = new UpdateReleaseInfo(
            TagName: "v1.3.1",
            Version: new Version(1, 3, 1),
            VersionText: "1.3.1",
            Title: "Keytile v1.3.1",
            ReleaseNotes: "",
            HtmlUrl: "https://github.com/korea-hkh/Keytile/releases/tag/v1.3.1",
            PublishedAt: DateTimeOffset.UtcNow,
            InstallerAsset: new UpdateAssetInfo(
                "Keytile-Setup-v1.3.1-x64.exe",
                "https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-Setup-v1.3.1-x64.exe",
                payload.Length),
            PortableZipAsset: null,
            ChecksumsAsset: new UpdateAssetInfo(
                "SHA256SUMS.txt",
                "https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/SHA256SUMS.txt",
                sumsBody.Length));

        using var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("SHA256SUMS.txt"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsBody) };

            if (url.StartsWith("https://github.com/"))
            {
                var redir = new HttpResponseMessage(HttpStatusCode.Found);
                redir.Headers.Location = new Uri("https://objects.githubusercontent.com/assets/setup.exe");
                return redir;
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        });

        using var svc = new UpdateService(handler, () => new Version(1, 3, 0), _tempDir);
        var dl = await svc.DownloadAndVerifyAsync(release, preferInstaller: true);

        Assert.True(dl.Success, dl.ErrorMessage);
        Assert.True(dl.IsInstallerPackage);
        Assert.NotNull(dl.DownloadedFilePath);
        Assert.True(File.Exists(dl.DownloadedFilePath));
        Assert.Equal(expectedHash, dl.ActualSha256);
    }

    [Fact]
    public async Task DownloadAndVerifyAsync_RejectsTamperedSha256AndUnsafeRedirect()
    {
        byte[] payload = Encoding.UTF8.GetBytes("tampered-payload");
        string wrongHash = new string('0', 64);
        string sumsBody = $"{wrongHash}  Keytile-Setup-v1.3.1-x64.exe\n";

        var release = new UpdateReleaseInfo(
            "v1.3.1", new Version(1, 3, 1), "1.3.1", "Keytile v1.3.1", "",
            "https://github.com/korea-hkh/Keytile/releases/tag/v1.3.1", null,
            new UpdateAssetInfo("Keytile-Setup-v1.3.1-x64.exe",
                "https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/Keytile-Setup-v1.3.1-x64.exe",
                payload.Length),
            null,
            new UpdateAssetInfo("SHA256SUMS.txt",
                "https://github.com/korea-hkh/Keytile/releases/download/v1.3.1/SHA256SUMS.txt",
                sumsBody.Length));

        using var handlerTampered = new StubHttpHandler(req =>
            req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsBody) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });

        using var svcTampered = new UpdateService(handlerTampered, () => new Version(1, 3, 0), _tempDir);
        var failHash = await svcTampered.DownloadAndVerifyAsync(release, preferInstaller: true);
        Assert.False(failHash.Success);
        Assert.Contains("SHA-256", failHash.ErrorMessage ?? string.Empty);

        // Unsafe redirect to third-party host must be blocked
        using var handlerBadRedir = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sumsBody) };

            var redir = new HttpResponseMessage(HttpStatusCode.Found);
            redir.Headers.Location = new Uri("https://evil.example.com/setup.exe");
            return redir;
        });

        using var svcBadRedir = new UpdateService(handlerBadRedir, () => new Version(1, 3, 0), _tempDir);
        var failRedir = await svcBadRedir.DownloadAndVerifyAsync(release, preferInstaller: true);
        Assert.False(failRedir.Success);
        Assert.Contains("허용되지 않은", failRedir.ErrorMessage ?? string.Empty);
    }

    [Fact]
    public void ExtractPortableZipSafely_ExtractsValidZipAndBlocksZipSlip()
    {
        // Valid ZIP
        string goodZip = Path.Combine(_tempDir, "good.zip");
        using (var arc = ZipFile.Open(goodZip, ZipArchiveMode.Create))
        {
            var entry = arc.CreateEntry("Keytile.exe");
            using var s = entry.Open();
            s.Write(Encoding.UTF8.GetBytes("MZ"));
        }

        string outDir = Path.Combine(_tempDir, "extracted-good");
        UpdateService.ExtractPortableZipSafely(goodZip, outDir);
        Assert.True(File.Exists(Path.Combine(outDir, "Keytile.exe")));

        // Zip-Slip malicious ZIP
        string badZip = Path.Combine(_tempDir, "bad.zip");
        using (var arc = ZipFile.Open(badZip, ZipArchiveMode.Create))
        {
            var entry = arc.CreateEntry("../../outside-escape.txt");
            using var s = entry.Open();
            s.Write(Encoding.UTF8.GetBytes("escape"));
        }

        string badOut = Path.Combine(_tempDir, "extracted-bad");
        Assert.Throws<InvalidDataException>(() => UpdateService.ExtractPortableZipSafely(badZip, badOut));
    }

    [Fact]
    public void AppConfig_DeepClone_PreservesAutoUpdateSettings()
    {
        var cfg = AppConfig.CreateDefault();
        cfg.General.EnableAutoUpdateCheck = false;
        cfg.General.SkippedUpdateVersion = "1.3.1";

        var clone = cfg.DeepClone();
        Assert.False(clone.General.EnableAutoUpdateCheck);
        Assert.Equal("1.3.1", clone.General.SkippedUpdateVersion);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
