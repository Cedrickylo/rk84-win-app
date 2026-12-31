using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using RK84Lighting.Core.Storage;
using RK84Lighting.Core.Updates;
using Xunit;

namespace RK84Lighting.Tests;

public sealed class UpdateServiceTests
{
    private sealed class StubConnectivityChecker : INetworkConnectivityChecker
    {
        public bool Online { get; set; }
        public event Action? NetworkRestored { add { } remove { } }
        public bool IsInternetAvailable() => Online;
        public void Dispose() { }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public int CallCount { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(_handler(request));
        }
    }

    [Theory]
    [InlineData("1.2.0", "v1.2.0", false)]
    [InlineData("1.2.0+abc1234", "v1.2.0", false)]
    [InlineData("1.2.0", "v1.2.1", true)]
    [InlineData("1.2.0", "v1.10.0", true)]
    [InlineData("1.3.0", "v1.2.9", false)]
    [InlineData("1.2.0", "v1.3.0-rc.1", false)]
    [InlineData("1.3.0-rc.1", "v1.3.0", true)]
    [InlineData("1.2.0", "invalid-tag", false)]
    public void SemVerComparer_EvaluatesStableReleasesAccurately(string current, string candidate, bool expectedNewer)
    {
        Assert.Equal(expectedNewer, SemVerComparer.IsNewerStableRelease(current, candidate));
    }

    [Fact]
    public void IsCheckDue_RespectsToggleAndDayInterval()
    {
        var now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);

        Assert.False(GitHubUpdateService.IsCheckDue(new UpdateOptions { AutoCheckEnabled = false, LastCheckedUtc = null }, now));
        Assert.True(GitHubUpdateService.IsCheckDue(new UpdateOptions { AutoCheckEnabled = true, LastCheckedUtc = null }, now));
        Assert.False(GitHubUpdateService.IsCheckDue(new UpdateOptions { AutoCheckEnabled = true, CheckIntervalDays = 7, LastCheckedUtc = now.AddDays(-6) }, now));
        Assert.True(GitHubUpdateService.IsCheckDue(new UpdateOptions { AutoCheckEnabled = true, CheckIntervalDays = 7, LastCheckedUtc = now.AddDays(-7) }, now));
        Assert.True(GitHubUpdateService.IsCheckDue(new UpdateOptions { AutoCheckEnabled = true, CheckIntervalDays = 1, LastCheckedUtc = now.AddHours(-25) }, now));
    }

    [Fact]
    public async Task CheckForUpdateAsync_WhenOffline_SkipsWithoutHttpCallOrError()
    {
        var net = new StubConnectivityChecker { Online = false };
        var http = new StubHttpMessageHandler(_ => throw new InvalidOperationException("HTTP should not be called when offline"));
        using var svc = new GitHubUpdateService("1.2.0", net, http);

        var res = await svc.CheckForUpdateAsync(new UpdateOptions(), isManual: false);

        Assert.Equal(UpdateCheckOutcome.Offline, res.Outcome);
        Assert.Equal(0, http.CallCount);
    }

    [Fact]
    public async Task CheckForUpdateAsync_ParsesReleaseAssetsAndStripsChecksumsBlock()
    {
        const string json = """
        {
          "tag_name": "v1.3.0",
          "name": "RK84 Lighting v1.3.0",
          "draft": false,
          "prerelease": false,
          "published_at": "2026-12-31T08:00:00Z",
          "html_url": "https://github.com/Cedrickylo/rk84-win-app/releases/tag/v1.3.0",
          "body": "### Added\n- Background updater\n\n### Checksums (SHA-256)\n```text\nabcd1234  RK84Lighting-Setup-1.3.0.exe\n```",
          "assets": [
            {
              "name": "RK84Lighting-Setup-1.3.0.exe",
              "browser_download_url": "https://example.test/RK84Lighting-Setup-1.3.0.exe",
              "size": 4200000
            },
            {
              "name": "RK84Lighting-1.3.0-win-x64-portable.zip",
              "browser_download_url": "https://example.test/RK84Lighting-1.3.0-win-x64-portable.zip",
              "size": 6800000
            },
            {
              "name": "SHA256SUMS.txt",
              "browser_download_url": "https://example.test/SHA256SUMS.txt",
              "size": 210
            }
          ]
        }
        """;

        var net = new StubConnectivityChecker { Online = true };
        var http = new StubHttpMessageHandler(_ =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            msg.Headers.ETag = new EntityTagHeaderValue("\"etag-130\"");
            return msg;
        });

        using var svc = new GitHubUpdateService("1.2.0", net, http);
        var res = await svc.CheckForUpdateAsync(new UpdateOptions(), isManual: true);

        Assert.Equal(UpdateCheckOutcome.UpdateAvailable, res.Outcome);
        Assert.Equal("\"etag-130\"", res.ETag);
        Assert.NotNull(res.Release);
        Assert.Equal("1.3.0", res.Release!.Version);
        Assert.Equal("RK84Lighting-Setup-1.3.0.exe", res.Release.InstallerAssetName);
        Assert.Equal("RK84Lighting-1.3.0-win-x64-portable.zip", res.Release.PortableAssetName);
        Assert.Equal("https://example.test/SHA256SUMS.txt", res.Release.ChecksumsDownloadUrl);
        Assert.Contains("Background updater", res.Release.ReleaseNotesMarkdown);
        Assert.DoesNotContain("Checksums (SHA-256)", res.Release.ReleaseNotesMarkdown);
    }

    [Fact]
    public void ParseRelease_PrefersCompactOnlineInstallerOverOfflineInstallerRegardlessOfOrder()
    {
        var dto = new GitHubReleaseDto
        {
            TagName = "v1.4.0",
            Name = "RK84 Lighting v1.4.0",
            Draft = false,
            Prerelease = false,
            HtmlUrl = "https://github.com/Cedrickylo/rk84-win-app/releases/tag/v1.4.0",
            Body = "### Added\n- Offline installer option",
            Assets = new List<GitHubAssetDto>
            {
                new()
                {
                    Name = "RK84Lighting-Setup-1.4.0-offline.exe",
                    BrowserDownloadUrl = "https://example.test/RK84Lighting-Setup-1.4.0-offline.exe",
                    Size = 62_000_000
                },
                new()
                {
                    Name = "RK84Lighting-Setup-1.4.0.exe",
                    BrowserDownloadUrl = "https://example.test/RK84Lighting-Setup-1.4.0.exe",
                    Size = 4_200_000
                },
                new()
                {
                    Name = "RK84Lighting-1.4.0-win-x64-portable.zip",
                    BrowserDownloadUrl = "https://example.test/RK84Lighting-1.4.0-win-x64-portable.zip",
                    Size = 6_800_000
                }
            }
        };

        var release = GitHubUpdateService.ParseRelease(dto);

        Assert.NotNull(release);
        Assert.Equal("RK84Lighting-Setup-1.4.0.exe", release!.InstallerAssetName);
        Assert.Equal("https://example.test/RK84Lighting-Setup-1.4.0.exe", release.InstallerDownloadUrl);
        Assert.Equal(4_200_000, release.InstallerSizeBytes);
    }

    [Fact]
    public void ParseRelease_IgnoresOfflineInstallerWhenNoOnlineInstallerAssetExists()
    {
        var dto = new GitHubReleaseDto
        {
            TagName = "v1.4.0",
            Name = "RK84 Lighting v1.4.0",
            Draft = false,
            Prerelease = false,
            Assets = new List<GitHubAssetDto>
            {
                new()
                {
                    Name = "RK84Lighting-Setup-1.4.0-offline.exe",
                    BrowserDownloadUrl = "https://example.test/RK84Lighting-Setup-1.4.0-offline.exe",
                    Size = 64_000_000
                }
            }
        };

        var release = GitHubUpdateService.ParseRelease(dto);

        Assert.NotNull(release);
        Assert.Null(release!.InstallerAssetName);
        Assert.Null(release.InstallerDownloadUrl);
    }

    [Fact]
    public async Task CheckForUpdateAsync_Handles304NotModifiedAndNetworkExceptionsGracefully()
    {
        var net = new StubConnectivityChecker { Online = true };
        var notModHttp = new StubHttpMessageHandler(req =>
        {
            Assert.True(req.Headers.Contains("If-None-Match"));
            return new HttpResponseMessage(HttpStatusCode.NotModified);
        });

        using (var svc = new GitHubUpdateService("1.3.0", net, notModHttp))
        {
            var res = await svc.CheckForUpdateAsync(new UpdateOptions { LastETag = "\"etag-130\"" }, isManual: false);
            Assert.Equal(UpdateCheckOutcome.NotModified, res.Outcome);
        }

        var failingHttp = new StubHttpMessageHandler(_ => throw new HttpRequestException("Simulated DNS failure"));
        using (var svc = new GitHubUpdateService("1.3.0", net, failingHttp))
        {
            var res = await svc.CheckForUpdateAsync(new UpdateOptions(), isManual: true);
            Assert.Equal(UpdateCheckOutcome.Error, res.Outcome);
        }
    }

    [Fact]
    public async Task DownloadAndVerifyUpdateAsync_ValidatesSha256AndRejectsTamperedPayload()
    {
        var payloadBytes = Encoding.UTF8.GetBytes("RK84-Installer-Test-Payload-v1.3.0");
        var validHash = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();
        var checksumsContent = $"{validHash}  RK84Lighting-Setup-9.9.9.exe\n";

        var net = new StubConnectivityChecker { Online = true };
        var goodHttp = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(checksumsContent) };

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payloadBytes) };
        });

        var release = new ReleaseInfo
        {
            Version = "9.9.9-test-" + Guid.NewGuid().ToString("N")[..6],
            TagName = "v9.9.9",
            InstallerAssetName = "RK84Lighting-Setup-9.9.9.exe",
            InstallerDownloadUrl = "https://example.test/RK84Lighting-Setup-9.9.9.exe",
            InstallerSizeBytes = payloadBytes.Length,
            ChecksumsDownloadUrl = "https://example.test/SHA256SUMS.txt"
        };

        string? downloadedPath = null;
        try
        {
            using var svc = new GitHubUpdateService("1.2.0", net, goodHttp);
            var verifyingCalled = false;
            downloadedPath = await svc.DownloadAndVerifyUpdateAsync(
                release,
                UpdateInstallMode.Installer,
                progress: null,
                onVerifying: () => verifyingCalled = true);

            Assert.True(verifyingCalled);
            Assert.True(File.Exists(downloadedPath));
            Assert.Equal(payloadBytes, await File.ReadAllBytesAsync(downloadedPath));
        }
        finally
        {
            if (downloadedPath is not null)
            {
                var dir = Path.GetDirectoryName(downloadedPath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
        }

        // Tampered payload must fail integrity check and leave no .part residue
        var badHttp = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(checksumsContent) };

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("TAMPERED")) };
        });

        using var badSvc = new GitHubUpdateService("1.2.0", net, badHttp);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            badSvc.DownloadAndVerifyUpdateAsync(release, UpdateInstallMode.Installer));

        var expectedDir = Path.Combine(UpdateApplier.GetTempUpdateRootDirectory(), release.Version);
        Assert.False(File.Exists(Path.Combine(expectedDir, "RK84Lighting-Setup-9.9.9.exe.part")));
        if (Directory.Exists(expectedDir))
            Directory.Delete(expectedDir, recursive: true);
    }

    [Fact]
    public void AppStateStore_PersistsUpdateOptionsCleanly()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"rk84-test-state-{Guid.NewGuid():N}.json");
        try
        {
            var store = new AppStateStore(tempFile);
            var doc = store.Load();
            doc.Updates.AutoCheckEnabled = false;
            doc.Updates.CheckIntervalDays = 14;
            doc.Updates.SkippedVersion = "1.3.0";
            doc.Updates.LastNotifiedVersion = "1.3.0";
            doc.Updates.LastETag = "\"abc\"";
            doc.Updates.LastCheckedUtc = new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
            store.Save(doc);

            var reloaded = new AppStateStore(tempFile).Load();
            Assert.False(reloaded.Updates.AutoCheckEnabled);
            Assert.Equal(14, reloaded.Updates.CheckIntervalDays);
            Assert.Equal("1.3.0", reloaded.Updates.SkippedVersion);
            Assert.Equal("1.3.0", reloaded.Updates.LastNotifiedVersion);
            Assert.Equal("\"abc\"", reloaded.Updates.LastETag);
            Assert.Equal(doc.Updates.LastCheckedUtc, reloaded.Updates.LastCheckedUtc);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }
}
