using RK84Lighting.Core.Layout;
using RK84Lighting.Core.Models;

namespace RK84Lighting.Core.Hid;

/// <summary>
/// Builds 65-byte HID Feature Reports (Report ID 0x0A) for Royal Kludge RK84N RGB keyboards.
/// Supports:
/// 1. Standard built-in hardware lighting presets (1 packet, persistent in onboard memory)
/// 2. Persistent per-key RGB custom layout (1 mode packet + 7 RGB packets, header 0x03 0x7E 0x01)
/// 3. Transient live per-key RGB frames (7 RGB packets, header 0x06 0x00, zero onboard flash wear)
/// </summary>
public static class Rk84Protocol
{
    public const int BufferSize = 65;
    public const byte ReportId = 0x0A;
    public const int CustomLightPacketCount = 7;

    public static IReadOnlyList<Rk84ModeInfo> AllModes { get; } = new Rk84ModeInfo[]
    {
        new(Rk84LightMode.Steady,                 "Steady",                  "Solid",     SupportsColor: true,  SupportsSpeed: false),
        new(Rk84LightMode.Breathing,              "Breathing",               "Ambient",   SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.Custom,                 "Custom Per-Key",          "Custom",    SupportsColor: false, SupportsSpeed: false, IsPerKey: true),
        new(Rk84LightMode.NeonStream,             "Neon Stream",             "Wave",      SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.SineWave,               "Sine Wave",               "Wave",      SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.Neon,                   "Neon Cycle",              "Ambient",   SupportsColor: false, SupportsSpeed: true),
        new(Rk84LightMode.Ambilight,              "Ambilight",               "Ambient",   SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.Streamer,               "Streamer",                "Wave",      SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.StarsTwinkle,           "Stars Twinkle",           "Ambient",   SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.RainbowRoulette,        "Rainbow Roulette",        "Wave",      SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.RotatingWindmill,       "Rotating Windmill",       "Motion",    SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.RotatingStorm,          "Rotating Storm",          "Motion",    SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.DiagonalTransformation, "Diagonal Transformation", "Wave",      SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.LayerUponLayer,         "Layer Upon Layer",        "Motion",    SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.RichAndHonored,         "Rich And Honored",        "Motion",    SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.MarqueeEffect,          "Marquee Effect",          "Motion",    SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.SerpentineHorseRace,    "Serpentine Horse Race",   "Motion",    SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.RetroSnake,             "Retro Snake",             "Motion",    SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.RipplesShining,         "Ripples Shining",         "Reactive",  SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.ShadowDisappear,        "Shadow Disappear",        "Reactive",  SupportsColor: true,  SupportsSpeed: true),
        new(Rk84LightMode.FlashAway,              "Flash Away",              "Reactive",  SupportsColor: true,  SupportsSpeed: true),
    };

    /// <summary>
    /// Builds a single 65-byte standard lighting configuration packet.
    /// </summary>
    public static byte[] BuildStandardLightReport(Rk84LightingState state)
    {
        var buffer = new byte[BufferSize];
        buffer[0] = ReportId;
        buffer[1] = 0x01;
        buffer[2] = 0x01;
        buffer[3] = 0x02;
        buffer[4] = 0x29;
        buffer[5] = (byte)state.Mode;
        buffer[6] = 0x00;
        buffer[7] = (byte)Math.Clamp(state.Speed, 1, 5);
        buffer[8] = state.Enabled ? (byte)Math.Clamp(state.Brightness, 0, 5) : (byte)0;

        if (!state.RainbowColors)
        {
            buffer[9] = state.SolidColor.R;
            buffer[10] = state.SolidColor.G;
            buffer[11] = state.SolidColor.B;
        }

        buffer[12] = state.RainbowColors ? (byte)0x01 : (byte)0x00;
        buffer[13] = (byte)Math.Clamp(state.Sleep, 1, 5);

        return buffer;
    }

    /// <summary>
    /// Builds the full 8-packet persistent per-key RGB update (1 standard mode=Custom packet + 7 RGB data packets).
    /// Persists in RK84 onboard memory so it stays active when switching to Bluetooth or 2.4GHz.
    /// </summary>
    public static List<byte[]> BuildPersistentPerKeyReports(Rk84LightingState state)
    {
        var customState = state.Clone();
        customState.Mode = Rk84LightMode.Custom;

        var reports = new List<byte[]>(1 + CustomLightPacketCount)
        {
            BuildStandardLightReport(customState)
        };

        var ledFullBuffer = BuildRgbTripletBuffer(state.PerKeyColors, 1.0);
        var ledCursor = 0;

        for (var i = 0; i < CustomLightPacketCount; i++)
        {
            var packet = new byte[BufferSize];
            packet[0] = ReportId;
            packet[1] = CustomLightPacketCount;
            packet[2] = (byte)(i + 1);

            var payloadStart = 3;
            if (i == 0)
            {
                packet[3] = 0x03; // persistent custom light flag
                packet[4] = 0x7E;
                packet[5] = 0x01; // custom slot 1
                payloadStart = 6;
            }

            for (var b = payloadStart; b < BufferSize && ledCursor < ledFullBuffer.Length; b++)
            {
                packet[b] = ledFullBuffer[ledCursor++];
            }

            reports.Add(packet);
        }

        return reports;
    }

    /// <summary>
    /// Builds a 7-packet transient per-key RGB frame (header 0x06 0x00).
    /// Does not write to onboard flash, avoiding flash wear during frequent live/Windows sync updates.
    /// </summary>
    public static List<byte[]> BuildTransientPerKeyReports(
        IReadOnlyDictionary<int, RgbColor> perKeyColors,
        double brightnessScale = 1.0)
    {
        var reports = new List<byte[]>(CustomLightPacketCount);
        var ledFullBuffer = BuildRgbTripletBuffer(perKeyColors, brightnessScale);
        var ledCursor = 0;

        for (var i = 0; i < CustomLightPacketCount; i++)
        {
            var packet = new byte[BufferSize];
            packet[0] = ReportId;
            packet[1] = CustomLightPacketCount;
            packet[2] = (byte)(i + 1);

            var payloadStart = 3;
            if (i == 0)
            {
                packet[3] = 0x06; // transient live lighting flag
                packet[4] = 0x00;
                payloadStart = 5;
            }

            for (var b = payloadStart; b < BufferSize && ledCursor < ledFullBuffer.Length; b++)
            {
                packet[b] = ledFullBuffer[ledCursor++];
            }

            reports.Add(packet);
        }

        return reports;
    }

    /// <summary>
    /// Builds a 7-packet transient frame where every RK84 key is set to the same color.
    /// </summary>
    public static List<byte[]> BuildTransientSolidReports(RgbColor color, double brightnessScale = 1.0)
    {
        var map = new Dictionary<int, RgbColor>(Rk84KeyMap.Keys.Count);
        foreach (var key in Rk84KeyMap.Keys)
        {
            map[key.BufferIndex] = color;
        }
        return BuildTransientPerKeyReports(map, brightnessScale);
    }

    /// <summary>
    /// Builds the right set of packets for any Rk84LightingState.
    /// </summary>
    public static List<byte[]> BuildReportsForState(Rk84LightingState state)
    {
        if (state.Mode == Rk84LightMode.Custom)
        {
            return BuildPersistentPerKeyReports(state);
        }

        return new List<byte[]>(1) { BuildStandardLightReport(state) };
    }

    private static byte[] BuildRgbTripletBuffer(IReadOnlyDictionary<int, RgbColor> colors, double brightnessScale)
    {
        var buffer = new byte[CustomLightPacketCount * BufferSize];
        var scale = Math.Clamp(brightnessScale, 0.0, 1.0);

        foreach (var (bIndex, rawColor) in colors)
        {
            if (bIndex < 0 || bIndex > Rk84KeyMap.MaxBufferIndex)
                continue;

            var color = scale < 0.999 ? rawColor.Scale(scale) : rawColor;
            var offset = bIndex * 3;
            if (offset + 2 < buffer.Length)
            {
                buffer[offset] = color.R;
                buffer[offset + 1] = color.G;
                buffer[offset + 2] = color.B;
            }
        }

        return buffer;
    }
}
