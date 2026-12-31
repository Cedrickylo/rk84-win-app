using System.Reflection;

namespace RK84Lighting.Core.Updates;

/// <summary>
/// Semantic version normalization and comparison for stable GitHub Releases (vMAJOR.MINOR.PATCH).
/// </summary>
public static class SemVerComparer
{
    public static string GetCurrentAppVersion(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? Assembly.GetExecutingAssembly();

        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var cleaned = StripBuildMetadataAndPrefix(infoVer);
            if (!string.IsNullOrWhiteSpace(cleaned))
                return cleaned;
        }

        var v = asm.GetName().Version;
        if (v is not null)
        {
            var patch = Math.Max(0, v.Build);
            return $"{v.Major}.{v.Minor}.{patch}";
        }

        return "1.0.0";
    }

    public static string StripBuildMetadataAndPrefix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
            s = s[1..];

        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
            s = s[..plusIdx];

        return s.Trim();
    }

    /// <summary>
    /// Parses a strictly stable MAJOR.MINOR[.PATCH] version (rejects any pre-release suffix like -rc.1).
    /// </summary>
    public static bool TryParseStable(string? input, out Version version)
    {
        version = new Version(0, 0, 0);
        var cleaned = StripBuildMetadataAndPrefix(input);
        if (string.IsNullOrWhiteSpace(cleaned))
            return false;

        // Stable releases only: reject pre-release tags such as 1.3.0-rc.1 or 1.3.0-beta.2
        if (cleaned.Contains('-'))
            return false;

        return TryParseCoreNumeric(cleaned, out version);
    }

    /// <summary>
    /// Returns true if <paramref name="candidateTagOrVersion"/> is a valid stable release strictly newer than
    /// <paramref name="currentVersion"/>.
    /// </summary>
    public static bool IsNewerStableRelease(string? currentVersion, string? candidateTagOrVersion)
    {
        if (!TryParseStable(candidateTagOrVersion, out var candidate))
            return false;

        var currentCleaned = StripBuildMetadataAndPrefix(currentVersion);
        if (string.IsNullOrWhiteSpace(currentCleaned))
            return true;

        var currentIsPrerelease = false;
        var dashIdx = currentCleaned.IndexOf('-');
        if (dashIdx >= 0)
        {
            currentIsPrerelease = true;
            currentCleaned = currentCleaned[..dashIdx];
        }

        if (!TryParseCoreNumeric(currentCleaned, out var current))
            return false;

        var cmp = candidate.CompareTo(current);
        if (cmp > 0)
            return true;

        // A stable 1.3.0 release is newer than a 1.3.0-rc.1 prerelease
        return cmp == 0 && currentIsPrerelease;
    }

    private static bool TryParseCoreNumeric(string numericPart, out Version version)
    {
        version = new Version(0, 0, 0);
        var parts = numericPart.Split('.');
        if (parts.Length is < 2 or > 4)
            return false;

        if (!int.TryParse(parts[0], out var major) || major < 0) return false;
        if (!int.TryParse(parts[1], out var minor) || minor < 0) return false;

        var patch = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0))
            return false;

        var revision = 0;
        if (parts.Length == 4 && (!int.TryParse(parts[3], out revision) || revision < 0))
            return false;

        version = parts.Length == 4
            ? new Version(major, minor, patch, revision)
            : new Version(major, minor, patch, 0);
        return true;
    }
}
