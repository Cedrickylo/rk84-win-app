namespace RK84Lighting.Core.Updates;

public sealed class UpdateOptions
{
    public const int MinIntervalDays = 1;
    public const int MaxIntervalDays = 365;
    public const int DefaultIntervalDays = 7;

    /// <summary>When false, all scheduled background update checks are completely disabled (manual check still works).</summary>
    public bool AutoCheckEnabled { get; set; } = true;

    /// <summary>Number of days between automatic background checks (1–365).</summary>
    public int CheckIntervalDays { get; set; } = DefaultIntervalDays;

    /// <summary>UTC timestamp of the last completed online update check.</summary>
    public DateTime? LastCheckedUtc { get; set; }

    /// <summary>Cached GitHub API ETag for conditional If-None-Match requests (saves API rate limit).</summary>
    public string? LastETag { get; set; }

    /// <summary>Version string the user chose to skip (suppresses automatic notifications/banners for that version).</summary>
    public string? SkippedVersion { get; set; }

    /// <summary>Last version for which a Windows 11 notification was shown (prevents repeated notifications).</summary>
    public string? LastNotifiedVersion { get; set; }

    public int GetClampedIntervalDays() => Math.Clamp(CheckIntervalDays, MinIntervalDays, MaxIntervalDays);
}

public enum UpdateState
{
    Idle,
    Checking,
    UpToDate,
    UpdateAvailable,
    Offline,
    Downloading,
    Verifying,
    Installing,
    Error
}

public enum UpdateInstallMode
{
    Installer,
    Portable,
    Development
}

public sealed class ReleaseInfo
{
    public string Version { get; set; } = string.Empty;
    public string TagName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTimeOffset? PublishedAtUtc { get; set; }
    public string HtmlUrl { get; set; } = string.Empty;
    public string ReleaseNotesMarkdown { get; set; } = string.Empty;

    public string? InstallerAssetName { get; set; }
    public string? InstallerDownloadUrl { get; set; }
    public long InstallerSizeBytes { get; set; }

    public string? PortableAssetName { get; set; }
    public string? PortableDownloadUrl { get; set; }
    public long PortableSizeBytes { get; set; }

    public string? ChecksumsDownloadUrl { get; set; }

    public (string? AssetName, string? DownloadUrl, long SizeBytes) SelectAsset(UpdateInstallMode mode)
    {
        if (mode == UpdateInstallMode.Portable && !string.IsNullOrWhiteSpace(PortableDownloadUrl))
            return (PortableAssetName, PortableDownloadUrl, PortableSizeBytes);

        if (!string.IsNullOrWhiteSpace(InstallerDownloadUrl))
            return (InstallerAssetName, InstallerDownloadUrl, InstallerSizeBytes);

        if (!string.IsNullOrWhiteSpace(PortableDownloadUrl))
            return (PortableAssetName, PortableDownloadUrl, PortableSizeBytes);

        return (null, null, 0);
    }

    public ReleaseInfo Clone() => new()
    {
        Version = Version,
        TagName = TagName,
        Title = Title,
        PublishedAtUtc = PublishedAtUtc,
        HtmlUrl = HtmlUrl,
        ReleaseNotesMarkdown = ReleaseNotesMarkdown,
        InstallerAssetName = InstallerAssetName,
        InstallerDownloadUrl = InstallerDownloadUrl,
        InstallerSizeBytes = InstallerSizeBytes,
        PortableAssetName = PortableAssetName,
        PortableDownloadUrl = PortableDownloadUrl,
        PortableSizeBytes = PortableSizeBytes,
        ChecksumsDownloadUrl = ChecksumsDownloadUrl
    };
}

public sealed class UpdateStatusSnapshot
{
    public string CurrentVersion { get; set; } = string.Empty;
    public UpdateState State { get; set; } = UpdateState.Idle;
    public ReleaseInfo? AvailableRelease { get; set; }
    public string StatusMessage { get; set; } = string.Empty;
    public string ErrorMessage { get; set; } = string.Empty;
    public DateTime? LastCheckedUtc { get; set; }
    public double DownloadProgressPercent { get; set; }
    public long BytesDownloaded { get; set; }
    public long TotalBytes { get; set; }
    public double BytesPerSecond { get; set; }
    public UpdateInstallMode InstallMode { get; set; } = UpdateInstallMode.Installer;
    public bool IsBannerDismissed { get; set; }

    public UpdateStatusSnapshot Clone() => new()
    {
        CurrentVersion = CurrentVersion,
        State = State,
        AvailableRelease = AvailableRelease?.Clone(),
        StatusMessage = StatusMessage,
        ErrorMessage = ErrorMessage,
        LastCheckedUtc = LastCheckedUtc,
        DownloadProgressPercent = DownloadProgressPercent,
        BytesDownloaded = BytesDownloaded,
        TotalBytes = TotalBytes,
        BytesPerSecond = BytesPerSecond,
        InstallMode = InstallMode,
        IsBannerDismissed = IsBannerDismissed
    };
}

public readonly record struct UpdateDownloadProgress(
    long BytesDownloaded,
    long TotalBytes,
    double Percent,
    double BytesPerSecond);

public enum UpdateCheckOutcome
{
    UpdateAvailable,
    UpToDate,
    NotModified,
    Offline,
    Error
}

public sealed class UpdateCheckResult
{
    public UpdateCheckOutcome Outcome { get; init; }
    public ReleaseInfo? Release { get; init; }
    public string? ETag { get; init; }
    public string Message { get; init; } = string.Empty;
}
