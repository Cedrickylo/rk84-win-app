using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace RK84Lighting.Core.Updates;

public sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")]
    public string? TagName { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("body")]
    public string? Body { get; set; }

    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }

    [JsonPropertyName("draft")]
    public bool Draft { get; set; }

    [JsonPropertyName("prerelease")]
    public bool Prerelease { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("assets")]
    public List<GitHubAssetDto>? Assets { get; set; }
}

public sealed class GitHubAssetDto
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("browser_download_url")]
    public string? BrowserDownloadUrl { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(GitHubReleaseDto))]
internal sealed partial class UpdateJsonContext : JsonSerializerContext;

/// <summary>
/// Asynchronous GitHub Releases client for Cedrickylo/rk84-win-app (stable releases only).
/// Supports offline pre-flight skipping, ETag conditional requests, streaming downloads with progress,
/// and SHA-256 verification against SHA256SUMS.txt.
/// </summary>
public sealed partial class GitHubUpdateService : IDisposable
{
    public const string RepoOwner = "Cedrickylo";
    public const string RepoName = "rk84-win-app";
    public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
    public const string ReleasesPageUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";

    private readonly INetworkConnectivityChecker _connectivity;
    private readonly HttpClient _apiClient;
    private readonly HttpClient _downloadClient;
    private readonly string _currentVersion;
    private readonly string _latestReleaseUrl;
    private readonly bool _ownsConnectivity;
    private bool _disposed;

    public string CurrentVersion => _currentVersion;

    public GitHubUpdateService(
        string? currentVersion = null,
        INetworkConnectivityChecker? connectivity = null,
        HttpMessageHandler? httpMessageHandler = null,
        string? latestReleaseUrl = null)
    {
        _currentVersion = string.IsNullOrWhiteSpace(currentVersion)
            ? SemVerComparer.GetCurrentAppVersion()
            : SemVerComparer.StripBuildMetadataAndPrefix(currentVersion);
        _ownsConnectivity = connectivity is null;
        _connectivity = connectivity ?? new WindowsNetworkConnectivityChecker();
        _latestReleaseUrl = string.IsNullOrWhiteSpace(latestReleaseUrl) ? LatestReleaseApiUrl : latestReleaseUrl;

        var userAgent = $"RK84Lighting/{_currentVersion}";

        _apiClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : new HttpClient();
        _apiClient.Timeout = TimeSpan.FromSeconds(15);
        _apiClient.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        _apiClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _apiClient.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");

        _downloadClient = httpMessageHandler is not null
            ? new HttpClient(httpMessageHandler, disposeHandler: false)
            : new HttpClient();
        _downloadClient.Timeout = TimeSpan.FromMinutes(10);
        _downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    public static bool IsCheckDue(UpdateOptions options, DateTime utcNow)
    {
        if (!options.AutoCheckEnabled)
            return false;

        if (options.LastCheckedUtc is null)
            return true;

        var interval = TimeSpan.FromDays(options.GetClampedIntervalDays());
        return (utcNow - options.LastCheckedUtc.Value) >= interval;
    }

    public async Task<UpdateCheckResult> CheckForUpdateAsync(
        UpdateOptions options,
        bool isManual,
        CancellationToken ct = default)
    {
        if (!_connectivity.IsInternetAvailable())
        {
            return new UpdateCheckResult
            {
                Outcome = UpdateCheckOutcome.Offline,
                Message = "You're offline — connect to the internet to check for updates."
            };
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _latestReleaseUrl);
            if (!isManual && !string.IsNullOrWhiteSpace(options.LastETag))
                req.Headers.TryAddWithoutValidation("If-None-Match", options.LastETag);

            using var resp = await _apiClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (resp.StatusCode == HttpStatusCode.NotModified)
            {
                return new UpdateCheckResult
                {
                    Outcome = UpdateCheckOutcome.NotModified,
                    ETag = options.LastETag,
                    Message = "You're up to date."
                };
            }

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult
                {
                    Outcome = UpdateCheckOutcome.UpToDate,
                    Message = "No published releases found yet."
                };
            }

            if (resp.StatusCode == HttpStatusCode.Forbidden || (int)resp.StatusCode == 429)
            {
                return new UpdateCheckResult
                {
                    Outcome = UpdateCheckOutcome.Error,
                    Message = "GitHub rate limit reached. Please try again later."
                };
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Outcome = UpdateCheckOutcome.Error,
                    Message = $"GitHub returned HTTP {(int)resp.StatusCode}. Try again later."
                };
            }

            var etag = resp.Headers.ETag?.Tag;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var dto = await JsonSerializer.DeserializeAsync(stream, UpdateJsonContext.Default.GitHubReleaseDto, ct).ConfigureAwait(false);

            if (dto is null || dto.Draft || dto.Prerelease)
            {
                return new UpdateCheckResult
                {
                    Outcome = UpdateCheckOutcome.UpToDate,
                    ETag = etag,
                    Message = "You're up to date."
                };
            }

            var release = ParseRelease(dto);
            if (release is null)
            {
                return new UpdateCheckResult
                {
                    Outcome = UpdateCheckOutcome.UpToDate,
                    ETag = etag,
                    Message = "You're up to date."
                };
            }

            if (SemVerComparer.IsNewerStableRelease(_currentVersion, release.TagName))
            {
                return new UpdateCheckResult
                {
                    Outcome = UpdateCheckOutcome.UpdateAvailable,
                    Release = release,
                    ETag = etag,
                    Message = $"RK84 Lighting v{release.Version} is available."
                };
            }

            return new UpdateCheckResult
            {
                Outcome = UpdateCheckOutcome.UpToDate,
                Release = release,
                ETag = etag,
                Message = $"You're up to date (v{_currentVersion})."
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Network dropped mid-request, captive portal, DNS failure, or timeout
            if (!_connectivity.IsInternetAvailable())
            {
                return new UpdateCheckResult
                {
                    Outcome = UpdateCheckOutcome.Offline,
                    Message = "You're offline — connect to the internet to check for updates."
                };
            }

            return new UpdateCheckResult
            {
                Outcome = UpdateCheckOutcome.Error,
                Message = "Couldn't reach GitHub right now. Try again later."
            };
        }
    }

    public async Task<string> DownloadAndVerifyUpdateAsync(
        ReleaseInfo release,
        UpdateInstallMode mode,
        IProgress<UpdateDownloadProgress>? progress = null,
        Action? onVerifying = null,
        CancellationToken ct = default)
    {
        if (!_connectivity.IsInternetAvailable())
            throw new InvalidOperationException("You're offline — connect to the internet to download the update.");

        var (assetName, downloadUrl, expectedSize) = release.SelectAsset(mode);
        if (string.IsNullOrWhiteSpace(assetName) || string.IsNullOrWhiteSpace(downloadUrl))
            throw new InvalidOperationException("This release does not contain a compatible Windows download asset.");

        var safeVersion = string.Concat(release.Version.Split(Path.GetInvalidFileNameChars()));
        var versionDir = Path.Combine(UpdateApplier.GetTempUpdateRootDirectory(), string.IsNullOrWhiteSpace(safeVersion) ? "latest" : safeVersion);
        Directory.CreateDirectory(versionDir);

        var finalPath = Path.Combine(versionDir, assetName);
        var partPath = finalPath + ".part";

        try
        {
            using (var resp = await _downloadClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                var totalBytes = resp.Content.Headers.ContentLength ?? expectedSize;

                await using var source = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var dest = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

                var buffer = new byte[81920];
                long downloaded = 0;
                var sw = Stopwatch.StartNew();
                var lastReportMs = -1000L;

                while (true)
                {
                    var read = await source.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0) break;

                    await dest.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    downloaded += read;

                    var elapsedMs = sw.ElapsedMilliseconds;
                    if (elapsedMs - lastReportMs >= 100 || (totalBytes > 0 && downloaded >= totalBytes))
                    {
                        lastReportMs = elapsedMs;
                        var pct = totalBytes > 0 ? Math.Clamp(downloaded * 100.0 / totalBytes, 0.0, 100.0) : 0.0;
                        var bps = elapsedMs > 0 ? downloaded * 1000.0 / elapsedMs : 0.0;
                        progress?.Report(new UpdateDownloadProgress(downloaded, totalBytes, pct, bps));
                    }
                }

                await dest.FlushAsync(ct).ConfigureAwait(false);
            }

            onVerifying?.Invoke();

            if (!string.IsNullOrWhiteSpace(release.ChecksumsDownloadUrl))
            {
                var checksumsText = await _downloadClient.GetStringAsync(release.ChecksumsDownloadUrl, ct).ConfigureAwait(false);
                var expectedHash = ParseChecksumForFile(checksumsText, assetName);
                if (string.IsNullOrWhiteSpace(expectedHash))
                    throw new InvalidOperationException($"SHA-256 checksum for '{assetName}' was not found in SHA256SUMS.txt.");

                var valid = await VerifyFileSha256Async(partPath, expectedHash, ct).ConfigureAwait(false);
                if (!valid)
                    throw new InvalidOperationException("Downloaded update failed SHA-256 integrity verification.");
            }

            if (File.Exists(finalPath))
                File.Delete(finalPath);
            File.Move(partPath, finalPath);
            return finalPath;
        }
        catch
        {
            TryDeleteFile(partPath);
            throw;
        }
    }

    public static ReleaseInfo? ParseRelease(GitHubReleaseDto dto)
    {
        if (dto.Draft || dto.Prerelease)
            return null;

        if (!SemVerComparer.TryParseStable(dto.TagName, out _))
            return null;

        var cleanVersion = SemVerComparer.StripBuildMetadataAndPrefix(dto.TagName);
        var assets = dto.Assets ?? new List<GitHubAssetDto>();

        var setupInstallers = assets.Where(a =>
            !string.IsNullOrWhiteSpace(a.Name) &&
            a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            a.Name.Contains("Setup", StringComparison.OrdinalIgnoreCase)).ToList();

        // Prefer the compact online installer for in-app auto-updates when both online and offline installers exist
        var installer = setupInstallers.FirstOrDefault(a =>
            !a.Name!.Contains("offline", StringComparison.OrdinalIgnoreCase) &&
            !a.Name.Contains("self-contained", StringComparison.OrdinalIgnoreCase))
            ?? setupInstallers.FirstOrDefault();

        var portable = assets.FirstOrDefault(a =>
            !string.IsNullOrWhiteSpace(a.Name) &&
            a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
            a.Name.Contains("portable", StringComparison.OrdinalIgnoreCase));

        var checksums = assets.FirstOrDefault(a =>
            string.Equals(a.Name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase));

        return new ReleaseInfo
        {
            Version = cleanVersion,
            TagName = dto.TagName ?? $"v{cleanVersion}",
            Title = string.IsNullOrWhiteSpace(dto.Name) ? $"RK84 Lighting v{cleanVersion}" : dto.Name.Trim(),
            PublishedAtUtc = dto.PublishedAt,
            HtmlUrl = string.IsNullOrWhiteSpace(dto.HtmlUrl) ? ReleasesPageUrl : dto.HtmlUrl.Trim(),
            ReleaseNotesMarkdown = CleanReleaseNotes(dto.Body),
            InstallerAssetName = installer?.Name,
            InstallerDownloadUrl = installer?.BrowserDownloadUrl,
            InstallerSizeBytes = installer?.Size ?? 0,
            PortableAssetName = portable?.Name,
            PortableDownloadUrl = portable?.BrowserDownloadUrl,
            PortableSizeBytes = portable?.Size ?? 0,
            ChecksumsDownloadUrl = checksums?.BrowserDownloadUrl
        };
    }

    public static string CleanReleaseNotes(string? rawBody)
    {
        if (string.IsNullOrWhiteSpace(rawBody))
            return "No release notes were provided for this version.";

        var normalized = rawBody.Replace("\r\n", "\n").Trim();

        // Strip the auto-appended Checksums (SHA-256) section added by .github/workflows/release.yml
        var stripped = ChecksumsSectionRegex().Replace(normalized, string.Empty).Trim();
        return string.IsNullOrWhiteSpace(stripped) ? normalized : stripped;
    }

    public static string? ParseChecksumForFile(string? checksumsText, string fileName)
    {
        if (string.IsNullOrWhiteSpace(checksumsText) || string.IsNullOrWhiteSpace(fileName))
            return null;

        var lines = checksumsText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var match = Sha256LineRegex().Match(line);
            if (!match.Success) continue;

            var hash = match.Groups[1].Value;
            var name = match.Groups[2].Value.TrimStart('*').Trim();
            if (string.Equals(Path.GetFileName(name), fileName, StringComparison.OrdinalIgnoreCase))
                return hash.ToLowerInvariant();
        }

        return null;
    }

    public static async Task<bool> VerifyFileSha256Async(string filePath, string expectedSha256Hex, CancellationToken ct = default)
    {
        if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedSha256Hex))
            return false;

        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hashBytes = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        var actualHex = Convert.ToHexString(hashBytes);
        return string.Equals(actualHex, expectedSha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    [GeneratedRegex(@"(?ms)\n*###\s+Checksums\s*\(SHA-256\).*\z", RegexOptions.IgnoreCase)]
    private static partial Regex ChecksumsSectionRegex();

    [GeneratedRegex(@"^([0-9a-fA-F]{64})\s+(.+)$")]
    private static partial Regex Sha256LineRegex();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _apiClient.Dispose();
        _downloadClient.Dispose();
        if (_ownsConnectivity)
            _connectivity.Dispose();
    }
}
