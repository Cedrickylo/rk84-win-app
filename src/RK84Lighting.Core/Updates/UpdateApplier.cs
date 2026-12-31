using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Win32;

namespace RK84Lighting.Core.Updates;

/// <summary>
/// Detects how RK84 Lighting is deployed (Inno Setup install vs. Portable zip vs. Dev build)
/// and launches the verified update handoff cleanly with zero UAC prompts.
/// </summary>
public static class UpdateApplier
{
    private const string InnoUninstallSubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{8D4F6A2E-9C1B-4E7A-A521-4C8B9E0D1F34}_is1";

    public static string GetTempUpdateRootDirectory()
        => Path.Combine(Path.GetTempPath(), "RK84Lighting-Update");

    public static UpdateInstallMode DetectInstallMode(string? processPath = null)
    {
        var exePath = string.IsNullOrWhiteSpace(processPath) ? Environment.ProcessPath : processPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return UpdateInstallMode.Portable;

        var dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrWhiteSpace(dir))
            return UpdateInstallMode.Portable;

        if (File.Exists(Path.Combine(dir, "unins000.exe")))
            return UpdateInstallMode.Installer;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InnoUninstallSubKey, writable: false);
            var installLoc = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(installLoc))
            {
                var normLoc = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installLoc));
                var normDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                if (string.Equals(normLoc, normDir, StringComparison.OrdinalIgnoreCase))
                    return UpdateInstallMode.Installer;
            }
        }
        catch { }

        // Detect local dotnet Debug/Release output folder
        var normalized = dir.Replace('/', '\\');
        if (normalized.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase) ||
            normalized.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase))
        {
            return UpdateInstallMode.Development;
        }

        return UpdateInstallMode.Portable;
    }

    /// <summary>
    /// Removes leftover temporary update files on normal startup so updates leave zero disk residue.
    /// </summary>
    public static void CleanupTempUpdateArtifacts()
    {
        try
        {
            var root = GetTempUpdateRootDirectory();
            if (!Directory.Exists(root))
                return;

            // Keep files modified within the last 30 seconds in case a handoff script is still winding down
            var cutoff = DateTime.UtcNow.AddSeconds(-30);
            foreach (var entry in Directory.EnumerateFileSystemEntries(root))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(entry) > cutoff)
                        continue;

                    if (Directory.Exists(entry))
                        Directory.Delete(entry, recursive: true);
                    else if (File.Exists(entry))
                        File.Delete(entry);
                }
                catch { }
            }

            if (!Directory.EnumerateFileSystemEntries(root).Any())
                Directory.Delete(root, recursive: false);
        }
        catch { }
    }

    /// <summary>
    /// Launches the verified installer or portable swapper. Caller should immediately flush state
    /// and shut down both the UI and background service processes right after this returns.
    /// </summary>
    public static void LaunchUpdateHandoff(
        string verifiedAssetPath,
        UpdateInstallMode mode,
        int servicePid)
    {
        if (!File.Exists(verifiedAssetPath))
            throw new FileNotFoundException("Verified update file was not found.", verifiedAssetPath);

        if (mode == UpdateInstallMode.Portable &&
            verifiedAssetPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            LaunchPortableSwapper(verifiedAssetPath, servicePid);
            return;
        }

        // Installer mode (and Development mode test): launch Inno Setup with /SILENT (native Windows 11 progress bar, zero clicks, zero UAC)
        Process.Start(new ProcessStartInfo
        {
            FileName = verifiedAssetPath,
            Arguments = "/SILENT /CLOSEAPPLICATIONS /NORESTART /LAUNCHAFTERUPDATE",
            UseShellExecute = true
        });
    }

    private static void LaunchPortableSwapper(string verifiedZipPath, int servicePid)
    {
        var currentExe = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine current executable path.");
        var targetDir = Path.GetDirectoryName(currentExe)
            ?? throw new InvalidOperationException("Unable to determine current application directory.");

        var workDir = Path.Combine(GetTempUpdateRootDirectory(), $"portable-{Guid.NewGuid():N}");
        var extractDir = Path.Combine(workDir, "extracted");
        Directory.CreateDirectory(extractDir);
        ZipFile.ExtractToDirectory(verifiedZipPath, extractDir, overwriteFiles: true);

        var scriptPath = Path.Combine(workDir, "apply-update.ps1");
        var escapedExtract = EscapePsSingleQuoted(extractDir);
        var escapedTarget = EscapePsSingleQuoted(targetDir);
        var escapedExe = EscapePsSingleQuoted(currentExe);
        var escapedWork = EscapePsSingleQuoted(workDir);

        var script = $$"""
$ErrorActionPreference = 'SilentlyContinue'
$servicePid = {{servicePid}}
$targetExe = '{{escapedExe}}'
$deadline = (Get-Date).AddSeconds(20)
while ((Get-Date) -lt $deadline) {
    $running = Get-Process -Name 'RK84Lighting' -ErrorAction SilentlyContinue | Where-Object {
        $_.Id -eq $servicePid -or $_.Path -eq $targetExe
    }
    if (-not $running) { break }
    Start-Sleep -Milliseconds 250
}
Start-Sleep -Milliseconds 300
Copy-Item -Path '{{escapedExtract}}\*' -Destination '{{escapedTarget}}' -Recurse -Force
Start-Process -FilePath '{{escapedExe}}'
Start-Sleep -Milliseconds 500
Remove-Item -Path '{{escapedWork}}' -Recurse -Force
""";

        File.WriteAllText(scriptPath, script, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private static string EscapePsSingleQuoted(string value) => value.Replace("'", "''");
}
