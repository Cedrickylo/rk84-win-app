using System.Globalization;

namespace RK84Lighting.Core.Models;

public readonly record struct RgbColor(byte R, byte G, byte B)
{
    public static readonly RgbColor Black = new(0, 0, 0);
    public static readonly RgbColor White = new(255, 255, 255);
    public static readonly RgbColor WindowsBlue = new(0, 120, 212);

    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";

    public static RgbColor FromHex(string hex, RgbColor? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return fallback ?? White;

        var span = hex.AsSpan().Trim();
        if (span.StartsWith("#"))
            span = span[1..];

        if (span.Length == 8)
            span = span[2..]; // strip alpha

        if (span.Length == 6 &&
            byte.TryParse(span[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return new RgbColor(r, g, b);
        }

        return fallback ?? White;
    }

    /// <summary>
    /// Converts a Windows ARGB uint (e.g. from HKCU\Software\Microsoft\Lighting Color or DWM) to RgbColor.
    /// </summary>
    public static RgbColor FromArgb(uint argb)
    {
        var r = (byte)((argb >> 16) & 0xFF);
        var g = (byte)((argb >> 8) & 0xFF);
        var b = (byte)(argb & 0xFF);
        return new RgbColor(r, g, b);
    }

    /// <summary>
    /// Converts a Windows ABGR (COLORREF / AccentColor DWORD) to RgbColor.
    /// </summary>
    public static RgbColor FromAbgr(uint abgr)
    {
        var r = (byte)(abgr & 0xFF);
        var g = (byte)((abgr >> 8) & 0xFF);
        var b = (byte)((abgr >> 16) & 0xFF);
        return new RgbColor(r, g, b);
    }

    public RgbColor Scale(double factor)
    {
        var clamped = Math.Clamp(factor, 0.0, 1.0);
        return new RgbColor(
            (byte)Math.Round(R * clamped),
            (byte)Math.Round(G * clamped),
            (byte)Math.Round(B * clamped));
    }
}

/// <summary>
/// Hardware RGB lighting mode bytes for Royal Kludge RK84N RGB (VID 0x258A, PID 0x00C8).
/// Matches rangoli ModeModel::RGBModes.
/// </summary>
public enum Rk84LightMode : byte
{
    NeonStream = 0x01,
    RipplesShining = 0x02,
    RotatingWindmill = 0x03,
    SineWave = 0x04,
    RainbowRoulette = 0x05,
    StarsTwinkle = 0x06,
    LayerUponLayer = 0x07,
    RichAndHonored = 0x08,
    MarqueeEffect = 0x09,
    RotatingStorm = 0x0A,
    SerpentineHorseRace = 0x0B,
    RetroSnake = 0x0C,
    DiagonalTransformation = 0x0D,
    Custom = 0x0E,
    Ambilight = 0x0F,
    Streamer = 0x10,
    Steady = 0x11,
    Breathing = 0x12,
    Neon = 0x13,
    ShadowDisappear = 0x14,
    FlashAway = 0x15
}

public sealed record Rk84ModeInfo(
    Rk84LightMode Mode,
    string Name,
    string Category,
    bool SupportsColor,
    bool SupportsSpeed,
    bool IsPerKey = false);

public sealed class Rk84LightingState
{
    public bool Enabled { get; set; } = true;
    public Rk84LightMode Mode { get; set; } = Rk84LightMode.Steady;
    /// <summary>Hardware brightness level 0..5 (0 = Off, 5 = Max).</summary>
    public int Brightness { get; set; } = 5;
    /// <summary>Hardware animation speed 1..5.</summary>
    public int Speed { get; set; } = 3;
    /// <summary>Hardware sleep timeout setting 1..5 (5 = longest / never).</summary>
    public int Sleep { get; set; } = 5;
    /// <summary>When true, firmware uses rainbow / mixed colors instead of SolidColor.</summary>
    public bool RainbowColors { get; set; } = false;
    public RgbColor SolidColor { get; set; } = RgbColor.WindowsBlue;
    /// <summary>Per-key custom colors keyed by RK84 buffer index (bIndex 0..95).</summary>
    public Dictionary<int, RgbColor> PerKeyColors { get; set; } = new();

    public Rk84LightingState Clone() => new()
    {
        Enabled = Enabled,
        Mode = Mode,
        Brightness = Brightness,
        Speed = Speed,
        Sleep = Sleep,
        RainbowColors = RainbowColors,
        SolidColor = SolidColor,
        PerKeyColors = new Dictionary<int, RgbColor>(PerKeyColors)
    };
}
