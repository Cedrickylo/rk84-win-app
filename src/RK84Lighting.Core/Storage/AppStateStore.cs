using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using RK84Lighting.Core.Automation;
using RK84Lighting.Core.Layout;
using RK84Lighting.Core.Models;
using RK84Lighting.Core.Updates;

namespace RK84Lighting.Core.Storage;

public sealed class WindowsSyncOptions
{
    public bool EnableWindowsSync { get; set; } = true;
    public bool MirrorDynamicLightingSettings { get; set; } = true;
    public bool TurnOffOnLock { get; set; } = true;
    /// <summary>0 = Off (0%), 1 = Dim (20%), 2 = Low (40%).</summary>
    public int LockBrightnessLevel { get; set; } = 0;
    public bool TurnOffOnSleep { get; set; } = true;
    public bool UseFlashSafeTransientSync { get; set; } = false;
}

public sealed class LockKeyIndicatorOptions
{
    public bool EnableCapsLockIndicator { get; set; } = true;
    public RgbColor CapsLockColor { get; set; } = new(255, 185, 0);
    /// <summary>RK84 buffer index for colored Caps Lock indicator (default 2 = Tab, since RK84 firmware hardwires Caps key LED to white).</summary>
    public int CapsLockKeyIndex { get; set; } = 2;
    public bool EnableScrollLockIndicator { get; set; } = false;
    public RgbColor ScrollLockColor { get; set; } = new(0, 204, 106);
    /// <summary>RK84 buffer index for Scroll Lock visual indicator (default 84 = Pause).</summary>
    public int ScrollLockKeyIndex { get; set; } = 84;
}

public sealed class IdleDimOptions
{
    public bool Enabled { get; set; } = false;
    public int IdleMinutes { get; set; } = 5;
    /// <summary>0 = Off (0%), 1 = Dim (20%), 2 = Low (40%).</summary>
    public int IdleBrightnessLevel { get; set; } = 1;
}

public sealed class NightScheduleOptions
{
    public bool Enabled { get; set; } = false;
    public int StartHour { get; set; } = 22;
    public int EndHour { get; set; } = 7;
    public int NightBrightnessLevel { get; set; } = 1;
    public string? NightProfileId { get; set; }
}

public sealed class AppProfileRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ProcessName { get; set; } = string.Empty;
    public string ProfileId { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
}

public sealed class GlobalHotkeyOptions
{
    public bool Enabled { get; set; } = false;
}

public sealed class KeyBlockerOptions
{
    /// <summary>Enables the Key Blocker feature and its Ctrl+Alt+F10 toggle combo.</summary>
    public bool FeatureEnabled { get; set; } = true;
    /// <summary>Whether the selected keys are currently blocked.</summary>
    public bool IsLocked { get; set; } = false;
    /// <summary>Virtual key codes blocked when IsLocked is true (defaults to Home, End, PgUp, PgDn).</summary>
    public List<int> BlockedVirtualKeys { get; set; } = new(KeyBlockerService.DefaultBlockedVirtualKeys);
}

public enum AppBackdropPreference
{
    Mica,
    MicaAlt,
    Acrylic,
    None
}

public sealed class AppPreferences
{
    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimizedToTray { get; set; } = false;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool EnableMicaBackdrop { get; set; } = true;
    public string? BackdropType { get; set; } // Mica | MicaAlt | Acrylic | None (null migrates from EnableMicaBackdrop)
    public string Theme { get; set; } = "System"; // System | Dark | Light

    public AppBackdropPreference GetEffectiveBackdropPreference()
    {
        if (!string.IsNullOrWhiteSpace(BackdropType) &&
            Enum.TryParse<AppBackdropPreference>(BackdropType, ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return EnableMicaBackdrop ? AppBackdropPreference.Mica : AppBackdropPreference.None;
    }

    public void SetBackdropPreference(AppBackdropPreference pref)
    {
        BackdropType = pref.ToString();
        EnableMicaBackdrop = pref != AppBackdropPreference.None;
    }
}

public sealed class SavedLightingProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "New Profile";
    public string Description { get; set; } = string.Empty;
    public Rk84LightingState State { get; set; } = new();
}

public sealed class AppStateDocument
{
    public Rk84LightingState ActiveState { get; set; } = new();
    public WindowsSyncOptions WindowsSync { get; set; } = new();
    public LockKeyIndicatorOptions LockIndicators { get; set; } = new();
    public IdleDimOptions IdleDim { get; set; } = new();
    public NightScheduleOptions NightSchedule { get; set; } = new();
    public List<AppProfileRule> AppRules { get; set; } = new();
    public GlobalHotkeyOptions Hotkeys { get; set; } = new();
    public KeyBlockerOptions KeyBlocker { get; set; } = new();
    public AppPreferences Preferences { get; set; } = new();
    public UpdateOptions Updates { get; set; } = new();
    public List<SavedLightingProfile> Profiles { get; set; } = new();
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppStateDocument))]
[JsonSerializable(typeof(SavedLightingProfile))]
internal sealed partial class AppStateJsonContext : JsonSerializerContext;

public sealed class AppStateStore
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "RK84Lighting";

    public string FilePath { get; }

    public AppStateStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            FilePath = customFilePath;
        }
        else
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "RK84Lighting");
            FilePath = Path.Combine(dir, "state.json");
        }
    }

    public AppStateDocument Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var doc = JsonSerializer.Deserialize(json, AppStateJsonContext.Default.AppStateDocument);
                if (doc is not null)
                {
                    doc.ActiveState ??= new Rk84LightingState();
                    doc.WindowsSync ??= new WindowsSyncOptions();
                    doc.LockIndicators ??= new LockKeyIndicatorOptions();
                    doc.IdleDim ??= new IdleDimOptions();
                    doc.NightSchedule ??= new NightScheduleOptions();
                    doc.AppRules ??= new List<AppProfileRule>();
                    doc.Hotkeys ??= new GlobalHotkeyOptions();
                    doc.KeyBlocker ??= new KeyBlockerOptions();
                    if (doc.KeyBlocker.BlockedVirtualKeys is null || doc.KeyBlocker.BlockedVirtualKeys.Count == 0)
                        doc.KeyBlocker.BlockedVirtualKeys = new List<int>(KeyBlockerService.DefaultBlockedVirtualKeys);
                    doc.Preferences ??= new AppPreferences();
                    if (string.IsNullOrWhiteSpace(doc.Preferences.BackdropType))
                        doc.Preferences.SetBackdropPreference(doc.Preferences.GetEffectiveBackdropPreference());
                    doc.Updates ??= new UpdateOptions();
                    doc.Updates.CheckIntervalDays = doc.Updates.GetClampedIntervalDays();
                    doc.Profiles ??= CreateDefaultProfiles();
                    if (doc.Profiles.Count == 0)
                        doc.Profiles = CreateDefaultProfiles();
                    return doc;
                }
            }
        }
        catch
        {
            // Fall back to clean defaults if state file is corrupted
        }

        return new AppStateDocument
        {
            ActiveState = new Rk84LightingState
            {
                Enabled = true,
                Mode = Rk84LightMode.Steady,
                Brightness = 5,
                Speed = 3,
                Sleep = 5,
                RainbowColors = false,
                SolidColor = RgbColor.WindowsBlue
            },
            WindowsSync = new WindowsSyncOptions(),
            LockIndicators = new LockKeyIndicatorOptions(),
            IdleDim = new IdleDimOptions(),
            NightSchedule = new NightScheduleOptions(),
            AppRules = new List<AppProfileRule>(),
            Hotkeys = new GlobalHotkeyOptions(),
            Preferences = new AppPreferences(),
            Updates = new UpdateOptions(),
            Profiles = CreateDefaultProfiles()
        };
    }

    private string? _lastSavedJson;

    public void Save(AppStateDocument doc)
    {
        var json = JsonSerializer.Serialize(doc, AppStateJsonContext.Default.AppStateDocument);
        if (string.Equals(json, _lastSavedJson, StringComparison.Ordinal))
            return;

        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        File.WriteAllText(FilePath, json);
        _lastSavedJson = json;
    }

    public static void ExportProfileToFile(SavedLightingProfile profile, string targetFilePath)
    {
        var json = JsonSerializer.Serialize(profile, AppStateJsonContext.Default.SavedLightingProfile);
        File.WriteAllText(targetFilePath, json);
    }

    public static SavedLightingProfile? ImportProfileFromFile(string sourceFilePath)
    {
        var json = File.ReadAllText(sourceFilePath);
        var imported = JsonSerializer.Deserialize(json, AppStateJsonContext.Default.SavedLightingProfile);
        if (imported is null || imported.State is null)
            return null;

        imported.Id = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(imported.Name))
            imported.Name = Path.GetFileNameWithoutExtension(sourceFilePath);
        return imported;
    }

    public static void SetStartWithWindows(bool enable, string executablePath, bool startMinimized)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
        if (key is null) return;

        if (enable)
        {
            var args = startMinimized ? " --minimized" : string.Empty;
            key.SetValue(RunValueName, $"\"{executablePath}\"{args}");
        }
        else
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
    }

    public static bool IsStartWithWindowsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
        return key?.GetValue(RunValueName) is string s && !string.IsNullOrWhiteSpace(s);
    }

    public static List<SavedLightingProfile> CreateDefaultProfiles()
    {
        var gamingMap = new Dictionary<int, RgbColor>();
        foreach (var k in Rk84KeyMap.Keys)
        {
            if (Rk84KeyMap.WasdIndices.Contains(k.BufferIndex) || Rk84KeyMap.ArrowIndices.Contains(k.BufferIndex))
                gamingMap[k.BufferIndex] = new RgbColor(0, 183, 195);
            else if (k.Zone == "Function")
                gamingMap[k.BufferIndex] = new RgbColor(116, 77, 169);
            else if (k.Zone == "Modifiers")
                gamingMap[k.BufferIndex] = new RgbColor(46, 92, 168);
            else
                gamingMap[k.BufferIndex] = new RgbColor(24, 28, 38);
        }

        return new List<SavedLightingProfile>
        {
            new()
            {
                Id = "preset-warm-desk",
                Name = "Warm Minimal",
                Description = "Low-glare warm white steady glow for evening work",
                State = new Rk84LightingState
                {
                    Enabled = true,
                    Mode = Rk84LightMode.Steady,
                    Brightness = 3,
                    Speed = 3,
                    Sleep = 5,
                    RainbowColors = false,
                    SolidColor = new RgbColor(255, 196, 130)
                }
            },
            new()
            {
                Id = "preset-gaming-wasd",
                Name = "WASD & Arrows Focus",
                Description = "Per-key highlight on WASD and arrow keys over a muted deck",
                State = new Rk84LightingState
                {
                    Enabled = true,
                    Mode = Rk84LightMode.Custom,
                    Brightness = 5,
                    Speed = 3,
                    Sleep = 5,
                    PerKeyColors = gamingMap
                }
            },
            new()
            {
                Id = "preset-neon-stream",
                Name = "Neon Stream",
                Description = "Hardware rainbow wave across all 84 keys",
                State = new Rk84LightingState
                {
                    Enabled = true,
                    Mode = Rk84LightMode.NeonStream,
                    Brightness = 5,
                    Speed = 3,
                    Sleep = 5,
                    RainbowColors = true
                }
            }
        };
    }
}
