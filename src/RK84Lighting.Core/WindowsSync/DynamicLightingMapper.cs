using Microsoft.Win32;
using RK84Lighting.Core.Models;

namespace RK84Lighting.Core.WindowsSync;

public enum WindowsDynamicEffectType
{
    Solid = 0,
    Breathing = 1,
    Rainbow = 2,
    Wave = 3,
    Wheel = 4,
    Gradient = 5
}

public sealed record DynamicLightingSnapshot(
    bool HiveExists,
    bool AmbientLightingEnabled,
    int BrightnessPercent,
    int SpeedRaw,
    WindowsDynamicEffectType EffectType,
    bool UseSystemAccentColor,
    RgbColor PrimaryColor,
    RgbColor SecondaryColor,
    RgbColor SystemAccentColor,
    bool AppsUseLightTheme,
    bool TransparencyEnabled = true)
{
    public RgbColor EffectiveColor => UseSystemAccentColor ? SystemAccentColor : PrimaryColor;
}

public static class DynamicLightingMapper
{
    public const string LightingSubKey = @"Software\Microsoft\Lighting";
    public const string DwmSubKey = @"Software\Microsoft\Windows\DWM";
    public const string PersonalizeSubKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static DynamicLightingSnapshot ReadCurrentSnapshot()
    {
        var accent = ReadSystemAccentColor();
        var lightTheme = ReadAppsUseLightTheme();
        var transparency = ReadTransparencyEnabled();

        using var key = Registry.CurrentUser.OpenSubKey(LightingSubKey, writable: false);
        if (key is null)
        {
            return new DynamicLightingSnapshot(
                HiveExists: false,
                AmbientLightingEnabled: true,
                BrightnessPercent: 100,
                SpeedRaw: 5,
                EffectType: WindowsDynamicEffectType.Solid,
                UseSystemAccentColor: true,
                PrimaryColor: accent,
                SecondaryColor: RgbColor.Black,
                SystemAccentColor: accent,
                AppsUseLightTheme: lightTheme,
                TransparencyEnabled: transparency);
        }

        var enabled = ReadInt(key, "AmbientLightingEnabled", 1) != 0;
        var brightness = Math.Clamp(ReadInt(key, "Brightness", 100), 0, 100);
        var speed = Math.Clamp(ReadInt(key, "Speed", 5), 0, 10);
        var effectInt = ReadInt(key, "EffectType", 0);
        var useAccent = ReadInt(key, "UseSystemAccentColor", 1) != 0;
        var colorRaw = ReadUInt(key, "Color", 0xFFD47800);
        var color2Raw = ReadUInt(key, "Color2", 0xFF000000);

        var effect = Enum.IsDefined(typeof(WindowsDynamicEffectType), effectInt)
            ? (WindowsDynamicEffectType)effectInt
            : WindowsDynamicEffectType.Solid;

        return new DynamicLightingSnapshot(
            HiveExists: true,
            AmbientLightingEnabled: enabled,
            BrightnessPercent: brightness,
            SpeedRaw: speed,
            EffectType: effect,
            UseSystemAccentColor: useAccent,
            PrimaryColor: RgbColor.FromAbgr(colorRaw),
            SecondaryColor: RgbColor.FromAbgr(color2Raw),
            SystemAccentColor: accent,
            AppsUseLightTheme: lightTheme,
            TransparencyEnabled: transparency);
    }

    public static RgbColor ReadSystemAccentColor()
    {
        using var dwm = Registry.CurrentUser.OpenSubKey(DwmSubKey, writable: false);
        if (dwm is not null)
        {
            // AccentColor is stored as ABGR (COLORREF); ColorizationColor is stored as ARGB
            if (dwm.GetValue("AccentColor") is int accentInt)
                return RgbColor.FromAbgr(unchecked((uint)accentInt));

            if (dwm.GetValue("ColorizationColor") is int colInt)
                return RgbColor.FromArgb(unchecked((uint)colInt));
        }

        return RgbColor.WindowsBlue;
    }

    public static bool ReadAppsUseLightTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeSubKey, writable: false);
        return key is not null && ReadInt(key, "AppsUseLightTheme", 0) != 0;
    }

    public static bool ReadTransparencyEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeSubKey, writable: false);
        return key is null || ReadInt(key, "EnableTransparency", 1) != 0;
    }

    public static int MapBrightnessPercentToRk84(int percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        if (clamped == 0) return 0;
        return Math.Clamp((int)Math.Ceiling(clamped / 20.0), 1, 5);
    }

    public static int MapSpeedToRk84(int windowsSpeed)
    {
        // Windows Dynamic Lighting Speed is typically 0..10 (or 1..10)
        var clamped = Math.Clamp(windowsSpeed, 0, 10);
        return Math.Clamp((int)Math.Ceiling(Math.Max(1, clamped) / 2.0), 1, 5);
    }

    /// <summary>
    /// Translates Windows 11 Dynamic Lighting settings into the closest RK84 hardware lighting state.
    /// </summary>
    public static Rk84LightingState MapToRk84State(
        DynamicLightingSnapshot snapshot,
        bool accentColorOnly,
        int sleepLevel = 5)
    {
        var brightness = MapBrightnessPercentToRk84(snapshot.BrightnessPercent);
        var speed = MapSpeedToRk84(snapshot.SpeedRaw);

        if (accentColorOnly)
        {
            return new Rk84LightingState
            {
                Enabled = true,
                Mode = Rk84LightMode.Steady,
                Brightness = Math.Max(1, brightness),
                Speed = speed,
                Sleep = Math.Clamp(sleepLevel, 1, 5),
                RainbowColors = false,
                SolidColor = snapshot.SystemAccentColor
            };
        }

        var effectiveColor = snapshot.EffectiveColor;

        var (mode, rainbow) = snapshot.EffectType switch
        {
            WindowsDynamicEffectType.Solid     => (Rk84LightMode.Steady, false),
            WindowsDynamicEffectType.Breathing => (Rk84LightMode.Breathing, false),
            WindowsDynamicEffectType.Rainbow   => (Rk84LightMode.NeonStream, true),
            WindowsDynamicEffectType.Wave      => (Rk84LightMode.SineWave, false),
            WindowsDynamicEffectType.Wheel     => (Rk84LightMode.RainbowRoulette, true),
            WindowsDynamicEffectType.Gradient  => (Rk84LightMode.Ambilight, true),
            _                                  => (Rk84LightMode.Steady, false)
        };

        return new Rk84LightingState
        {
            Enabled = snapshot.AmbientLightingEnabled && brightness > 0,
            Mode = mode,
            Brightness = brightness,
            Speed = speed,
            Sleep = Math.Clamp(sleepLevel, 1, 5),
            RainbowColors = rainbow,
            SolidColor = effectiveColor
        };
    }

    private static int ReadInt(RegistryKey key, string name, int fallback)
    {
        var val = key.GetValue(name);
        return val switch
        {
            int i => i,
            long l => (int)l,
            _ => fallback
        };
    }

    private static uint ReadUInt(RegistryKey key, string name, uint fallback)
    {
        var val = key.GetValue(name);
        return val switch
        {
            int i => unchecked((uint)i),
            long l => unchecked((uint)l),
            _ => fallback
        };
    }
}
