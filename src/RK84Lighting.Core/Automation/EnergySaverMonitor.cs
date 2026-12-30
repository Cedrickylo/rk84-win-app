using System.Runtime.InteropServices;

namespace RK84Lighting.Core.Automation;

/// <summary>
/// Reliable, event-driven Windows Energy Saver / Battery Saver detector supporting:
/// - Windows 11 24H2+ (Build 26100+) three-state Energy Saver via GUID_ENERGY_SAVER_STATUS
///   (0 = Off, 1 = Standard, 2 = High Savings)
/// - Windows 10 / Windows 11 &lt;=23H2 Battery Saver via GUID_POWER_SAVING_STATUS
/// - Legacy kernel32 GetSystemPowerStatus().SystemStatusFlag fallback
/// Uses Win32 PowerSettingRegisterNotification (DEVICE_NOTIFY_CALLBACK) with zero polling.
/// </summary>
public sealed class EnergySaverMonitor : IDisposable
{
    private const uint DEVICE_NOTIFY_CALLBACK = 2;
    private const uint PBT_POWERSETTINGCHANGE = 0x8013;

    // Windows 11 24H2+ three-state Energy Saver: 0 = Off, 1 = Standard, 2 = High Savings
    public static readonly Guid GuidEnergySaverStatus = new("550E8400-E29B-41D4-A716-446655440000");

    // Windows 10 / Windows 11 <=23H2 two-state Battery Saver: 0 = Off, 1 = On
    public static readonly Guid GuidPowerSavingStatus = new("E00958C0-C213-4ACE-AC77-FECCED2EEEA5");

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(
        ref Guid settingGuid,
        uint flags,
        ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    private static readonly int DataFieldOffset =
        Marshal.OffsetOf<POWERBROADCAST_SETTING>(nameof(POWERBROADCAST_SETTING.Data)).ToInt32();

    // Static delegate reference kept alive for the process lifetime so GC never collects it while registered
    private static readonly DeviceNotifyCallbackRoutine StaticPowerCallback = OnPowerSettingCallback;
    private static readonly IntPtr StaticCallbackPtr = Marshal.GetFunctionPointerForDelegate(StaticPowerCallback);

    private readonly object _sync = new();
    private GCHandle _selfHandle;
    private IntPtr _energySaverRegHandle;
    private IntPtr _powerSavingRegHandle;
    private ManualResetEventSlim? _initialCallbackEvent;

    private uint _energySaverStatus;
    private uint _powerSavingStatus;
    private bool _legacyStatusFlag;
    private bool _isActive;
    private bool _started;
    private bool _disposed;

    public bool IsEnergySaverActive
    {
        get
        {
            lock (_sync)
                return _isActive;
        }
    }

    public event Action<bool>? EnergySaverChanged;

    /// <summary>
    /// Evaluates whether Energy Saver / Battery Saver is active from all supported OS signals.
    /// </summary>
    public static bool EvaluateIsActive(uint energySaverStatus, uint powerSavingStatus, bool legacySystemStatusFlag)
        => energySaverStatus != 0 || powerSavingStatus != 0 || legacySystemStatusFlag;

    /// <summary>
    /// Reads the legacy GetSystemPowerStatus().SystemStatusFlag (1 = Battery Saver on).
    /// </summary>
    public static bool ReadLegacySystemStatusFlag()
    {
        try
        {
            if (GetSystemPowerStatus(out var status))
                return status.SystemStatusFlag != 0;
        }
        catch { }

        return false;
    }

    /// <summary>
    /// Registers Win32 power-setting callbacks and waits briefly for the initial callback
    /// so startup immediately reflects the live Windows 11 24H2+ Energy Saver state.
    /// </summary>
    public void Start(int initialWaitMs = 150)
    {
        ManualResetEventSlim? waitEvent = null;

        lock (_sync)
        {
            if (_started || _disposed) return;
            _started = true;

            _legacyStatusFlag = ReadLegacySystemStatusFlag();
            _isActive = EvaluateIsActive(_energySaverStatus, _powerSavingStatus, _legacyStatusFlag);

            _selfHandle = GCHandle.Alloc(this, GCHandleType.Normal);
            _initialCallbackEvent = new ManualResetEventSlim(false);
            waitEvent = _initialCallbackEvent;

            var param = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = StaticCallbackPtr,
                Context = GCHandle.ToIntPtr(_selfHandle)
            };

            var energyGuid = GuidEnergySaverStatus;
            var energyRegResult = TryRegister(ref energyGuid, ref param, out _energySaverRegHandle);

            var legacyGuid = GuidPowerSavingStatus;
            var legacyRegResult = TryRegister(ref legacyGuid, ref param, out _powerSavingRegHandle);

            if (!energyRegResult && !legacyRegResult)
                waitEvent = null;
        }

        if (waitEvent is not null && initialWaitMs > 0)
        {
            try { waitEvent.Wait(initialWaitMs); } catch { }
        }
    }

    private static bool TryRegister(ref Guid guid, ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS param, out IntPtr handle)
    {
        handle = IntPtr.Zero;
        try
        {
            return PowerSettingRegisterNotification(ref guid, DEVICE_NOTIFY_CALLBACK, ref param, out handle) == 0
                   && handle != IntPtr.Zero;
        }
        catch
        {
            handle = IntPtr.Zero;
            return false;
        }
    }

    private static uint OnPowerSettingCallback(IntPtr context, uint type, IntPtr setting)
    {
        if (type != PBT_POWERSETTINGCHANGE || context == IntPtr.Zero || setting == IntPtr.Zero)
            return 0;

        try
        {
            var handle = GCHandle.FromIntPtr(context);
            if (handle.Target is not EnergySaverMonitor monitor)
                return 0;

            var header = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(setting);
            uint dataValue = header.DataLength >= 4
                ? unchecked((uint)Marshal.ReadInt32(setting, DataFieldOffset))
                : header.DataLength >= 1
                    ? Marshal.ReadByte(setting, DataFieldOffset)
                    : 0u;

            monitor.HandleSettingNotification(header.PowerSetting, dataValue);
        }
        catch
        {
            // Never allow managed exceptions to cross back into powrprof.dll
        }

        return 0;
    }

    private void HandleSettingNotification(Guid settingGuid, uint dataValue)
    {
        bool changed;
        bool newState;

        lock (_sync)
        {
            if (_disposed) return;

            if (settingGuid == GuidEnergySaverStatus)
            {
                _energySaverStatus = dataValue;
                _initialCallbackEvent?.Set();
            }
            else if (settingGuid == GuidPowerSavingStatus)
            {
                _powerSavingStatus = dataValue;
                if (_energySaverRegHandle == IntPtr.Zero)
                    _initialCallbackEvent?.Set();
            }
            else
            {
                return;
            }

            _legacyStatusFlag = ReadLegacySystemStatusFlag();
            newState = EvaluateIsActive(_energySaverStatus, _powerSavingStatus, _legacyStatusFlag);
            changed = newState != _isActive;
            _isActive = newState;
        }

        if (changed)
            EnergySaverChanged?.Invoke(newState);
    }

    public void Dispose()
    {
        IntPtr h1;
        IntPtr h2;
        GCHandle gcHandle;
        ManualResetEventSlim? initEvt;

        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;

            h1 = _energySaverRegHandle;
            h2 = _powerSavingRegHandle;
            _energySaverRegHandle = IntPtr.Zero;
            _powerSavingRegHandle = IntPtr.Zero;

            gcHandle = _selfHandle;
            _selfHandle = default;

            initEvt = _initialCallbackEvent;
            _initialCallbackEvent = null;
        }

        if (h1 != IntPtr.Zero)
        {
            try { PowerSettingUnregisterNotification(h1); } catch { }
        }
        if (h2 != IntPtr.Zero)
        {
            try { PowerSettingUnregisterNotification(h2); } catch { }
        }

        if (gcHandle.IsAllocated)
            gcHandle.Free();

        initEvt?.Dispose();
    }
}
