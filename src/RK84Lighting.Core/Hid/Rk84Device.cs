using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using RK84Lighting.Core.Models;

namespace RK84Lighting.Core.Hid;

public sealed record Rk84DeviceInfo(
    string DevicePath,
    ushort VendorId,
    ushort ProductId,
    string ModelName,
    string ProductString,
    string ManufacturerString,
    ushort UsagePage,
    ushort Usage,
    ushort FeatureReportByteLength,
    ushort InputReportByteLength,
    ushort OutputReportByteLength,
    string CollectionTag,
    bool IsControlInterface)
{
    public string VidPidHex => $"{VendorId:X4}:{ProductId:X4}";
}

public sealed record HidSendResult(bool Success, int PacketsSent, string? ErrorMessage = null);

/// <summary>
/// Pure user-mode Windows HID communication for Royal Kludge RK84 keyboards.
/// Uses standard Win32 hid.dll Feature Reports without custom drivers.
/// </summary>
public sealed partial class Rk84HidService
{
    public const ushort RoyalKludgeVendorId = 0x258A;

    public static IReadOnlyDictionary<ushort, string> KnownRk84Pids { get; } = new Dictionary<ushort, string>
    {
        [0x00C8] = "RK84N RGB",
        [0x010D] = "RK84RGB N Wired",
        [0x00F3] = "RK84Pro N RGB",
        [0x00F4] = "RK84 RGB ISO",
        [0x0059] = "RK84 RGB",
    };

    private readonly object _ioLock = new();

    [GeneratedRegex(@"&col(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ColRegex();

    /// <summary>
    /// Enumerates all currently connected HID interfaces matching VID 0x258A (or all HID devices if vendorFilter is null).
    /// </summary>
    public List<Rk84DeviceInfo> EnumerateDevices(ushort? vendorFilter = RoyalKludgeVendorId)
    {
        var results = new List<Rk84DeviceInfo>();

        Win32HidNative.HidD_GetHidGuid(out var hidGuid);
        var deviceInfoSet = Win32HidNative.SetupDiGetClassDevs(
            ref hidGuid,
            null,
            IntPtr.Zero,
            Win32HidNative.DIGCF_PRESENT | Win32HidNative.DIGCF_DEVICEINTERFACE);

        if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1))
            return results;

        try
        {
            var interfaceData = new Win32HidNative.SP_DEVICE_INTERFACE_DATA
            {
                cbSize = Marshal.SizeOf<Win32HidNative.SP_DEVICE_INTERFACE_DATA>()
            };

            for (var index = 0;
                 Win32HidNative.SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref hidGuid, index, ref interfaceData);
                 index++)
            {
                var path = GetDeviceInterfacePath(deviceInfoSet, ref interfaceData);
                if (string.IsNullOrEmpty(path))
                    continue;

                if (vendorFilter.HasValue &&
                    !path.Contains($"vid_{vendorFilter.Value:x4}", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = ProbeDevicePath(path);
                if (info is not null && (!vendorFilter.HasValue || info.VendorId == vendorFilter.Value))
                {
                    results.Add(info);
                }
            }
        }
        finally
        {
            Win32HidNative.SetupDiDestroyDeviceInfoList(deviceInfoSet);
        }

        return results;
    }

    /// <summary>
    /// Finds the best active RK84 HID lighting control interface (65-byte Feature Report, preferring &amp;Col05).
    /// </summary>
    public Rk84DeviceInfo? FindActiveControlDevice()
    {
        var devices = EnumerateDevices(RoyalKludgeVendorId);

        // Priority 1: Known RK84 PID + Control interface (FeatureReportByteLength == 65) + Col05
        var exact = devices.FirstOrDefault(d =>
            KnownRk84Pids.ContainsKey(d.ProductId) &&
            d.IsControlInterface &&
            string.Equals(d.CollectionTag, "COL05", StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        // Priority 2: Known RK84 PID + any 65-byte Feature Report control interface
        var knownFallback = devices.FirstOrDefault(d =>
            KnownRk84Pids.ContainsKey(d.ProductId) && d.IsControlInterface);
        if (knownFallback is not null)
            return knownFallback;

        // Priority 3: Any VID 258A device exposing a 65-byte Feature Report (e.g., alternate revision or 2.4GHz dongle)
        return devices.FirstOrDefault(d => d.IsControlInterface);
    }

    public HidSendResult SendLightingState(Rk84DeviceInfo device, Rk84LightingState state)
    {
        var reports = Rk84Protocol.BuildReportsForState(state);
        return SendFeatureReports(device.DevicePath, reports);
    }

    public HidSendResult SendTransientSolid(Rk84DeviceInfo device, RgbColor color, double brightnessScale = 1.0)
    {
        var reports = Rk84Protocol.BuildTransientSolidReports(color, brightnessScale);
        return SendFeatureReports(device.DevicePath, reports);
    }

    public HidSendResult SendTransientPerKey(
        Rk84DeviceInfo device,
        IReadOnlyDictionary<int, RgbColor> colors,
        double brightnessScale = 1.0)
    {
        var reports = Rk84Protocol.BuildTransientPerKeyReports(colors, brightnessScale);
        return SendFeatureReports(device.DevicePath, reports);
    }

    public HidSendResult SendFeatureReports(string devicePath, IReadOnlyList<byte[]> reports)
    {
        if (reports.Count == 0)
            return new HidSendResult(true, 0);

        lock (_ioLock)
        {
            using var handle = OpenDevice(devicePath, requireWrite: true);
            if (handle.IsInvalid)
            {
                var err = Marshal.GetLastWin32Error();
                return new HidSendResult(false, 0, $"Unable to open HID device (Win32 error {err}: {new Win32Exception(err).Message})");
            }

            for (var i = 0; i < reports.Count; i++)
            {
                var report = reports[i];
                if (!Win32HidNative.HidD_SetFeature(handle, report, report.Length))
                {
                    var err = Marshal.GetLastWin32Error();
                    return new HidSendResult(
                        false,
                        i,
                        $"HidD_SetFeature failed on packet {i + 1}/{reports.Count} (Win32 error {err}: {new Win32Exception(err).Message})");
                }
            }

            return new HidSendResult(true, reports.Count);
        }
    }

    private static SafeFileHandle OpenDevice(string devicePath, bool requireWrite)
    {
        var access = requireWrite
            ? Win32HidNative.GENERIC_READ | Win32HidNative.GENERIC_WRITE
            : 0u;

        var handle = Win32HidNative.CreateFile(
            devicePath,
            access,
            Win32HidNative.FILE_SHARE_READ | Win32HidNative.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32HidNative.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        // Some Windows HID collections reject GENERIC_READ/WRITE for exclusive reasons but still allow HidD_SetFeature on access=0
        if (handle.IsInvalid && requireWrite)
        {
            handle.Dispose();
            handle = Win32HidNative.CreateFile(
                devicePath,
                0,
                Win32HidNative.FILE_SHARE_READ | Win32HidNative.FILE_SHARE_WRITE,
                IntPtr.Zero,
                Win32HidNative.OPEN_EXISTING,
                0,
                IntPtr.Zero);
        }

        return handle;
    }

    private static Rk84DeviceInfo? ProbeDevicePath(string path)
    {
        using var handle = OpenDevice(path, requireWrite: false);
        if (handle.IsInvalid)
            return null;

        var attrs = new Win32HidNative.HIDD_ATTRIBUTES
        {
            Size = Marshal.SizeOf<Win32HidNative.HIDD_ATTRIBUTES>()
        };
        if (!Win32HidNative.HidD_GetAttributes(handle, ref attrs))
            return null;

        ushort usagePage = 0, usage = 0, featLen = 0, inLen = 0, outLen = 0;
        if (Win32HidNative.HidD_GetPreparsedData(handle, out var preparsed))
        {
            try
            {
                if (Win32HidNative.HidP_GetCaps(preparsed, out var caps) == Win32HidNative.HIDP_STATUS_SUCCESS)
                {
                    usagePage = caps.UsagePage;
                    usage = caps.Usage;
                    featLen = caps.FeatureReportByteLength;
                    inLen = caps.InputReportByteLength;
                    outLen = caps.OutputReportByteLength;
                }
            }
            finally
            {
                Win32HidNative.HidD_FreePreparsedData(preparsed);
            }
        }

        var prodBuf = new StringBuilder(128);
        var prodStr = Win32HidNative.HidD_GetProductString(handle, prodBuf, prodBuf.Capacity * 2)
            ? prodBuf.ToString().Trim()
            : string.Empty;

        var mfgBuf = new StringBuilder(128);
        var mfgStr = Win32HidNative.HidD_GetManufacturerString(handle, mfgBuf, mfgBuf.Capacity * 2)
            ? mfgBuf.ToString().Trim()
            : string.Empty;

        var colMatch = ColRegex().Match(path);
        var colTag = colMatch.Success ? $"COL{colMatch.Groups[1].Value}" : string.Empty;

        var modelName = KnownRk84Pids.TryGetValue(attrs.ProductID, out var known)
            ? known
            : string.IsNullOrWhiteSpace(prodStr) ? $"Royal Kludge ({attrs.ProductID:X4})" : prodStr;

        // Control interface uses 65-byte Feature Report (Report ID 0x0A)
        var isControl = featLen == Rk84Protocol.BufferSize;

        return new Rk84DeviceInfo(
            path,
            attrs.VendorID,
            attrs.ProductID,
            modelName,
            prodStr,
            mfgStr,
            usagePage,
            usage,
            featLen,
            inLen,
            outLen,
            colTag,
            isControl);
    }

    private static string? GetDeviceInterfacePath(
        IntPtr deviceInfoSet,
        ref Win32HidNative.SP_DEVICE_INTERFACE_DATA interfaceData)
    {
        Win32HidNative.SetupDiGetDeviceInterfaceDetail(
            deviceInfoSet,
            ref interfaceData,
            IntPtr.Zero,
            0,
            out var requiredSize,
            IntPtr.Zero);

        if (requiredSize <= 0)
            return null;

        var buffer = Marshal.AllocHGlobal(requiredSize);
        try
        {
            // SP_DEVICE_INTERFACE_DETAIL_DATA_W cbSize is 8 on 64-bit, 6 on 32-bit
            var cbSize = IntPtr.Size == 8 ? 8 : 6;
            Marshal.WriteInt32(buffer, cbSize);

            if (!Win32HidNative.SetupDiGetDeviceInterfaceDetail(
                    deviceInfoSet,
                    ref interfaceData,
                    buffer,
                    requiredSize,
                    out _,
                    IntPtr.Zero))
            {
                return null;
            }

            // DevicePath starts immediately after the 4-byte DWORD cbSize
            return Marshal.PtrToStringUni(IntPtr.Add(buffer, 4));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
