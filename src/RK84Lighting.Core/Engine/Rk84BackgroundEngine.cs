using RK84Lighting.Core.Automation;
using RK84Lighting.Core.Hid;
using RK84Lighting.Core.Ipc;
using RK84Lighting.Core.Layout;
using RK84Lighting.Core.Models;
using RK84Lighting.Core.Storage;
using RK84Lighting.Core.Updates;
using RK84Lighting.Core.WindowsSync;

namespace RK84Lighting.Core.Engine;

/// <summary>
/// Pure headless background service engine for RK84 Lighting (zero WPF/UI/GPU dependencies).
/// Owns USB HID I/O, Windows Dynamic Lighting sync, Lock Key indicators, Key Blocker,
/// automations, global hotkey handling, and debounced disk persistence.
/// </summary>
public sealed class Rk84BackgroundEngine : IDisposable
{
    private static readonly string[] DimLabels = { "Off (0%)", "Dim (20%)", "Low (40%)" };

    private readonly Action<Action> _postToOwnerThread;
    private readonly Rk84HidService _hidService = new();
    private readonly AppStateStore _store;
    private readonly WindowsSyncWatcher _windowsWatcher = new();
    private readonly EnergySaverMonitor _energySaverMonitor = new();
    private readonly KeyBlockerService _keyBlocker = new();
    private readonly INetworkConnectivityChecker _networkConnectivity;
    private readonly GitHubUpdateService _updateService;

    private readonly Timer _transientHeartbeatTimer;
    private readonly Timer _lockKeyTimer;
    private readonly Timer _automationTimer;
    private readonly Timer _diskSaveDebounceTimer;
    private readonly Timer _usbDebounceTimer;
    private readonly Timer _idleTrimTimer;
    private readonly Timer _updateCheckTimer;
    private readonly Timer _deferredUpdateCheckTimer;

    private AppStateDocument _document;
    private UpdateStatusSnapshot _updateStatus;
    private CancellationTokenSource? _updateCheckCts;
    private CancellationTokenSource? _updateDownloadCts;
    private bool _isUpdateCheckRunning;
    private bool _isUpdateDownloadRunning;
    private DynamicLightingSnapshot _windowsSnapshot;
    private Rk84DeviceInfo? _activeDevice;
    private List<Rk84DeviceInfo> _detectedDevices = new();
    private readonly List<string> _diagnosticLogs = new(40);

    private bool _isLocked;
    private bool _isSuspended;
    private bool _isIdleDimmed;
    private bool _isNightActive;
    private string? _activeAppRuleId;
    private Rk84LightingState? _stateBeforeAppRule;
    private bool _windowsSyncBeforeAppRule;

    private bool _transientActive;
    private Dictionary<int, RgbColor> _lastTransientFrame = new();
    private double _lastTransientScale = 1.0;

    private bool _lastCapsState;
    private bool _lastScrollState;
    private int _cycleProfileIndex;
    private bool _hasUiClient;
    private bool _dirtyDiskSave;
    private bool _hasUnsavedPerKeyChanges;
    private bool _isEnergySaverActive;
    private int _lockTimerIntervalMs;
    private int _automationTimerIntervalMs;
    private bool _disposed;

    public string ConnectionTitle { get; private set; } = "RK84N RGB";
    public string ConnectionSubtitle { get; private set; } = "Plug in USB-C to configure lighting. Saved layouts remain active on 2.4GHz and Bluetooth";
    public string LastSendStatus { get; private set; } = "Ready";
    public string ActiveAutomationBanner { get; private set; } = string.Empty;

    public bool IsConnected => _activeDevice is not null;
    public string ActiveModelName => _activeDevice?.ModelName ?? "RK84";
    public bool LightingEnabled => _document.ActiveState.Enabled;
    public bool EnableWindowsSync => _document.WindowsSync.EnableWindowsSync;
    public int Brightness => _document.ActiveState.Brightness;
    public bool KeyBlockerFeatureEnabled => _document.KeyBlocker.FeatureEnabled;
    public bool IsKeyBlockerLocked => _document.KeyBlocker.FeatureEnabled && _document.KeyBlocker.IsLocked;
    public bool GlobalHotkeysEnabled => _document.Hotkeys.Enabled;
    public string ThemePreference => _document.Preferences.Theme;
    public string? AvailableUpdateVersion =>
        _updateStatus.State is UpdateState.UpdateAvailable or UpdateState.Downloading or UpdateState.Verifying or UpdateState.Installing
            ? _updateStatus.AvailableRelease?.Version
            : null;

    public string TrayTooltip => IsConnected
        ? $"RK84 Lighting · {(LightingEnabled ? $"{Brightness * 20}%" : "Off")}{(EnableWindowsSync ? " · Win Sync" : "")}"
        : "RK84 Lighting · Not connected (Standby)";

    public event Action? TrayStateChanged;
    public event Action<string>? ThemePreferenceChanged;
    public event Action<bool>? HotkeysEnabledChanged;
    public event Action<bool>? KeyBlockerHotkeyChanged;
    public event Action<EngineSnapshot>? SnapshotUpdated;
    public event Action<ReleaseInfo>? UpdateAvailableNotificationRequested;
    public event Action? ShutdownRequested;

    public Rk84BackgroundEngine(
        Action<Action> postToOwnerThread,
        string? customStatePath = null,
        INetworkConnectivityChecker? connectivityChecker = null,
        GitHubUpdateService? updateService = null)
    {
        _postToOwnerThread = postToOwnerThread;
        _store = new AppStateStore(customStatePath);
        _networkConnectivity = connectivityChecker ?? new WindowsNetworkConnectivityChecker();
        _updateService = updateService ?? new GitHubUpdateService(connectivity: _networkConnectivity);

        _transientHeartbeatTimer = new Timer(_ => PostSafe(SendTransientHeartbeat), null, Timeout.Infinite, Timeout.Infinite);
        _lockKeyTimer = new Timer(_ => PostSafe(PollLockKeys), null, Timeout.Infinite, Timeout.Infinite);
        _automationTimer = new Timer(_ => PostSafe(TickAutomations), null, Timeout.Infinite, Timeout.Infinite);
        _diskSaveDebounceTimer = new Timer(_ => PostSafe(FlushDiskSave), null, Timeout.Infinite, Timeout.Infinite);
        _usbDebounceTimer = new Timer(_ => PostSafe(() => RefreshDevices(autoApplyOnFind: true)), null, Timeout.Infinite, Timeout.Infinite);
        _idleTrimTimer = new Timer(_ => PostSafe(TrimIfBackgroundIdle), null, Timeout.Infinite, Timeout.Infinite);
        _updateCheckTimer = new Timer(_ => PostSafe(CheckForUpdatesIfDue), null, Timeout.Infinite, Timeout.Infinite);
        _deferredUpdateCheckTimer = new Timer(_ => PostSafe(CheckForUpdatesIfDue), null, Timeout.Infinite, Timeout.Infinite);

        _document = _store.Load();
        _windowsSnapshot = DynamicLightingMapper.ReadCurrentSnapshot();
        _updateStatus = new UpdateStatusSnapshot
        {
            CurrentVersion = _updateService.CurrentVersion,
            State = UpdateState.Idle,
            LastCheckedUtc = _document.Updates.LastCheckedUtc,
            InstallMode = UpdateApplier.DetectInstallMode()
        };

        ApplyKeyBlockerFromDocument();

        _windowsWatcher.LightingOrAccentChanged += (_, snap) => PostSafe(() => HandleWindowsSnapshotChanged(snap));
        _windowsWatcher.SessionLockedChanged += (_, locked) => PostSafe(() => HandleSessionLock(locked));
        _windowsWatcher.SystemSuspendedChanged += (_, sleeping) => PostSafe(() => HandleSystemSleep(sleeping));
        _energySaverMonitor.EnergySaverChanged += active => PostSafe(() => HandleEnergySaverChanged(active));
        _networkConnectivity.NetworkRestored += () => PostSafe(() => ScheduleDeferredUpdateCheck(3000));
    }

    public void Start()
    {
        _lastCapsState = LockKeyMonitor.IsCapsLockOn();
        _lastScrollState = LockKeyMonitor.IsScrollLockOn();

        _energySaverMonitor.Start(initialWaitMs: 150);
        _isEnergySaverActive = _energySaverMonitor.IsEnergySaverActive;

        RefreshDevices(autoApplyOnFind: true);
        _windowsWatcher.Start();
        UpdateTimerStates();
        UpdateAutomationBanner();
        UpdatePowerState(trimWorkingSet: false);

        // Trim initial startup allocations once initialization settles
        _idleTrimTimer.Change(1800, Timeout.Infinite);

        // Clean up any leftover temp update files in background and arm coarse periodic update check
        _ = Task.Run(UpdateApplier.CleanupTempUpdateArtifacts);
        _updateCheckTimer.Change(TimeSpan.FromSeconds(20), TimeSpan.FromHours(6));
    }

    public void SetUiClientAttached(bool attached)
    {
        _hasUiClient = attached;
        UpdateTimerStates();
        UpdatePowerState(trimWorkingSet: false);
        if (attached)
            PushSnapshot();
        else
            _idleTrimTimer.Change(600, Timeout.Infinite);
    }

    public void NotifyUsbDeviceChanged()
    {
        if (_disposed) return;
        _usbDebounceTimer.Change(350, Timeout.Infinite);
    }

    public EngineSnapshot BuildSnapshot()
    {
        var liveDeck = _hasUiClient ? BuildLiveDeckColors() : new Dictionary<int, RgbColor>();
        return new EngineSnapshot
        {
            ServiceProcessId = Environment.ProcessId,
            Document = _document,
            ActiveDevice = _activeDevice,
            DetectedDevices = new List<Rk84DeviceInfo>(_detectedDevices),
            IsConnected = IsConnected,
            ConnectionTitle = ConnectionTitle,
            ConnectionSubtitle = ConnectionSubtitle,
            LastSendStatus = LastSendStatus,
            ActiveAutomationBanner = ActiveAutomationBanner,
            WindowsSnapshot = _windowsSnapshot,
            IsWindowsTransparencyEnabled = _windowsSnapshot.TransparencyEnabled,
            IsEnergySaverActive = _isEnergySaverActive,
            IsCapsLockActive = _lastCapsState,
            IsScrollLockActive = _lastScrollState,
            HasUnsavedPerKeyChanges = _hasUnsavedPerKeyChanges,
            LiveDeckColors = liveDeck,
            DiagnosticLogs = new List<string>(_diagnosticLogs),
            UpdateStatus = _updateStatus.Clone()
        };
    }

    public void HandleIpcCommand(IpcCommand cmd)
    {
        if (_disposed) return;

        switch (cmd.Type)
        {
            case IpcCommandType.GetSnapshot:
                PushSnapshot();
                break;

            case IpcCommandType.RefreshDevices:
                RefreshDevices(autoApplyOnFind: true);
                break;

            case IpcCommandType.ApplyManualState when cmd.LightingState is not null:
                ApplyManualStateFromUi(cmd.LightingState);
                break;

            case IpcCommandType.SendPerKeyPreview when cmd.PerKeyColors is not null:
                SendPerKeyTransientPreview(cmd.PerKeyColors, cmd.IntValue);
                break;

            case IpcCommandType.SavePerKeyToKeyboard when cmd.LightingState is not null:
                SavePerKeyToKeyboard(cmd.LightingState);
                break;

            case IpcCommandType.UpdateDocumentConfig when cmd.Document is not null:
                UpdateDocumentConfigFromUi(cmd.Document);
                break;

            case IpcCommandType.ApplyProfile when !string.IsNullOrWhiteSpace(cmd.StringValue):
                ApplyProfileById(cmd.StringValue);
                break;

            case IpcCommandType.ToggleLighting:
                ToggleLighting();
                break;

            case IpcCommandType.ToggleWindowsSync:
                ToggleWindowsSync();
                break;

            case IpcCommandType.ToggleKeyBlocker:
                ToggleKeyBlockerLock();
                break;

            case IpcCommandType.SetQuickBrightness:
                SetQuickBrightness(cmd.IntValue);
                break;

            case IpcCommandType.SyncWithWindowsNow:
                SyncWithWindowsNow();
                break;

            case IpcCommandType.SwitchToManualMode:
                SwitchToManualMode();
                break;

            case IpcCommandType.CheckForUpdatesNow:
                StartUpdateCheck(isManual: true);
                break;

            case IpcCommandType.DownloadAndInstallUpdate:
                StartDownloadAndInstallUpdate();
                break;

            case IpcCommandType.CancelUpdateDownload:
                CancelUpdateDownload();
                break;

            case IpcCommandType.SkipUpdateVersion:
                SkipAvailableUpdateVersion();
                break;

            case IpcCommandType.DismissUpdateBanner:
                _updateStatus.IsBannerDismissed = true;
                PushSnapshot();
                break;

            case IpcCommandType.ShutdownService:
                FlushDiskSave();
                ShutdownRequested?.Invoke();
                break;
        }
    }

    // --- Device Discovery ---

    public void RefreshDevices(bool autoApplyOnFind = false)
    {
        var all = _hidService.EnumerateDevices();
        _detectedDevices = all;

        var previousPath = _activeDevice?.DevicePath;
        var control = _hidService.FindActiveControlDevice();

        _activeDevice = control;

        if (control is not null)
        {
            ConnectionTitle = control.ModelName;
            ConnectionSubtitle = "Connected via USB-C";
            if (previousPath != control.DevicePath)
                Log($"Connected: {control.ModelName} [{control.VidPidHex} {control.CollectionTag}]");

            if (autoApplyOnFind || previousPath != control.DevicePath)
                ApplyEffectiveLighting();
        }
        else
        {
            ConnectionTitle = "RK84 Disconnected / Wireless";
            ConnectionSubtitle = "Connect via USB-C to adjust live lighting. Saved layouts stay active on 2.4GHz and Bluetooth";
            StopTransientHeartbeat();
            if (previousPath is not null)
                Log("Keyboard disconnected — entering low-power standby");
        }

        UpdateTimerStates();
        UpdatePowerState(trimWorkingSet: !IsConnected && !_hasUiClient);
        NotifyTrayAndUi();
    }

    // --- Tray / Hotkey / Quick Actions ---

    public void ToggleLighting()
    {
        if (_document.WindowsSync.EnableWindowsSync)
            _document.WindowsSync.EnableWindowsSync = false;

        _document.ActiveState.Enabled = !_document.ActiveState.Enabled;
        ApplyManualStateToHardware();
    }

    public void ToggleWindowsSync()
    {
        _document.WindowsSync.EnableWindowsSync = !_document.WindowsSync.EnableWindowsSync;
        ScheduleDiskSave();
        if (_document.WindowsSync.EnableWindowsSync)
            ApplyEffectiveLighting();
        else
            StopTransientHeartbeat();

        NotifyTrayAndUi();
    }

    public void SetQuickBrightness(int level)
    {
        level = Math.Clamp(level, 0, 5);
        if (_document.WindowsSync.EnableWindowsSync)
            _document.WindowsSync.EnableWindowsSync = false;

        _document.ActiveState.Enabled = level > 0;
        _document.ActiveState.Brightness = level;
        ApplyManualStateToHardware();
    }

    public void ToggleKeyBlockerLock()
    {
        if (!_document.KeyBlocker.FeatureEnabled) return;
        _document.KeyBlocker.IsLocked = !_document.KeyBlocker.IsLocked;
        ApplyKeyBlockerFromDocument();
        ScheduleDiskSave();
        UpdateAutomationBanner();

        var active = IsKeyBlockerLocked;
        var names = GetBlockedKeyNames();
        LastSendStatus = active
            ? $"Keys blocked ({(string.IsNullOrEmpty(names) ? "none" : names)})"
            : "Keys unlocked";
        Log(active ? $"Key blocker ON: {names}" : "Key blocker OFF");
        NotifyTrayAndUi();
    }

    public void HandleGlobalHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.ToggleLighting:
                ToggleLighting();
                Log("Hotkey: toggled keyboard lighting");
                break;
            case HotkeyAction.BrightnessUp:
                if (_document.WindowsSync.EnableWindowsSync)
                    _document.WindowsSync.EnableWindowsSync = false;
                _document.ActiveState.Enabled = true;
                _document.ActiveState.Brightness = Math.Clamp(_document.ActiveState.Brightness + 1, 1, 5);
                ApplyManualStateToHardware();
                Log($"Hotkey: brightness {_document.ActiveState.Brightness * 20}%");
                break;
            case HotkeyAction.BrightnessDown:
                if (_document.WindowsSync.EnableWindowsSync)
                    _document.WindowsSync.EnableWindowsSync = false;
                _document.ActiveState.Brightness = Math.Clamp(_document.ActiveState.Brightness - 1, 0, 5);
                _document.ActiveState.Enabled = _document.ActiveState.Brightness > 0;
                ApplyManualStateToHardware();
                Log($"Hotkey: brightness {_document.ActiveState.Brightness * 20}%");
                break;
            case HotkeyAction.CycleProfile:
                if (_document.Profiles.Count > 0)
                {
                    _cycleProfileIndex = (_cycleProfileIndex + 1) % _document.Profiles.Count;
                    var p = _document.Profiles[_cycleProfileIndex];
                    ApplyProfile(p);
                    Log($"Hotkey: switched to profile '{p.Name}'");
                }
                break;
            case HotkeyAction.ToggleKeyBlocker:
                ToggleKeyBlockerLock();
                break;
        }
    }

    // --- UI Command Implementations ---

    private void ApplyManualStateFromUi(Rk84LightingState state)
    {
        StopTransientHeartbeat();
        if (_document.WindowsSync.EnableWindowsSync)
            _document.WindowsSync.EnableWindowsSync = false;

        _document.ActiveState = state.Clone();
        ApplyManualStateToHardware();
    }

    private void SendPerKeyTransientPreview(Dictionary<int, RgbColor> colors, int brightness)
    {
        _document.ActiveState.PerKeyColors = new Dictionary<int, RgbColor>(colors);
        _hasUnsavedPerKeyChanges = true;

        if (_activeDevice is not null)
        {
            var map = new Dictionary<int, RgbColor>(colors);
            ApplyLockKeyColorsToFrame(map);
            var scale = Math.Clamp(brightness / 5.0, 0.2, 1.0);
            var res = _hidService.SendTransientPerKey(_activeDevice, map, scale);
            if (res.Success)
                LastSendStatus = "Live preview active — save to persist";
        }

        PushSnapshot();
    }

    private void SavePerKeyToKeyboard(Rk84LightingState state)
    {
        StopTransientHeartbeat();
        _document.WindowsSync.EnableWindowsSync = false;
        _document.ActiveState = state.Clone();
        _document.ActiveState.Mode = Rk84LightMode.Custom;
        _document.ActiveState.Enabled = true;

        ScheduleDiskSave(immediate: true);

        if (_activeDevice is null)
        {
            LastSendStatus = "Saved locally — connect USB-C to write to keyboard";
            _hasUnsavedPerKeyChanges = false;
            NotifyTrayAndUi();
            return;
        }

        var result = _hidService.SendLightingState(_activeDevice, _document.ActiveState);
        if (result.Success)
        {
            _hasUnsavedPerKeyChanges = false;
            LastSendStatus = $"Saved 84-key layout to keyboard ({result.PacketsSent} packets)";
            Log($"Saved persistent per-key layout ({result.PacketsSent} packets)");
            ReapplyLockKeyOverlayIfNeeded();
        }
        else
        {
            LastSendStatus = $"HID error: {result.ErrorMessage}";
            Log($"Error: {result.ErrorMessage}");
        }

        NotifyTrayAndUi();
    }

    private void UpdateDocumentConfigFromUi(AppStateDocument incoming)
    {
        var prevWinSync = _document.WindowsSync.EnableWindowsSync;
        var prevMirror = _document.WindowsSync.MirrorDynamicLightingSettings;
        var prevCapsEnabled = _document.LockIndicators.EnableCapsLockIndicator;
        var prevCapsColor = _document.LockIndicators.CapsLockColor;
        var prevCapsKey = _document.LockIndicators.CapsLockKeyIndex;
        var prevScrollEnabled = _document.LockIndicators.EnableScrollLockIndicator;
        var prevScrollColor = _document.LockIndicators.ScrollLockColor;
        var prevScrollKey = _document.LockIndicators.ScrollLockKeyIndex;
        var prevIdleEnabled = _document.IdleDim.Enabled;
        var prevNightEnabled = _document.NightSchedule.Enabled;
        var prevNightStart = _document.NightSchedule.StartHour;
        var prevNightEnd = _document.NightSchedule.EndHour;
        var prevNightBright = _document.NightSchedule.NightBrightnessLevel;
        var prevNightProfile = _document.NightSchedule.NightProfileId;
        var prevHotkeys = _document.Hotkeys.Enabled;
        var prevKeyBlockerFeature = _document.KeyBlocker.FeatureEnabled;
        var prevKeyBlockerLocked = _document.KeyBlocker.IsLocked;
        var prevTheme = _document.Preferences.Theme;
        var prevAutoUpdate = _document.Updates.AutoCheckEnabled;
        var prevUpdateDays = _document.Updates.GetClampedIntervalDays();

        _document.WindowsSync = incoming.WindowsSync ?? _document.WindowsSync;
        _document.WindowsSync.UseFlashSafeTransientSync = true;
        _document.LockIndicators = incoming.LockIndicators ?? _document.LockIndicators;
        _document.IdleDim = incoming.IdleDim ?? _document.IdleDim;
        _document.NightSchedule = incoming.NightSchedule ?? _document.NightSchedule;
        _document.AppRules = incoming.AppRules ?? _document.AppRules;
        _document.Hotkeys = incoming.Hotkeys ?? _document.Hotkeys;
        _document.KeyBlocker = incoming.KeyBlocker ?? _document.KeyBlocker;
        _document.Preferences = incoming.Preferences ?? _document.Preferences;
        if (incoming.Updates is not null)
        {
            _document.Updates.AutoCheckEnabled = incoming.Updates.AutoCheckEnabled;
            _document.Updates.CheckIntervalDays = incoming.Updates.GetClampedIntervalDays();
        }
        if (incoming.Profiles is { Count: > 0 })
            _document.Profiles = incoming.Profiles;

        if (!_document.KeyBlocker.FeatureEnabled && _document.KeyBlocker.IsLocked)
            _document.KeyBlocker.IsLocked = false;

        ApplyKeyBlockerFromDocument();

        if (prevHotkeys != _document.Hotkeys.Enabled)
            HotkeysEnabledChanged?.Invoke(_document.Hotkeys.Enabled);

        if (prevKeyBlockerFeature != _document.KeyBlocker.FeatureEnabled)
            KeyBlockerHotkeyChanged?.Invoke(_document.KeyBlocker.FeatureEnabled);

        if (prevKeyBlockerLocked != _document.KeyBlocker.IsLocked)
        {
            var names = GetBlockedKeyNames();
            LastSendStatus = IsKeyBlockerLocked
                ? $"Keys blocked ({(string.IsNullOrEmpty(names) ? "none" : names)})"
                : "Keys unlocked";
            Log(IsKeyBlockerLocked ? $"Key blocker ON: {names}" : "Key blocker OFF");
        }

        if (!string.Equals(prevTheme, _document.Preferences.Theme, StringComparison.OrdinalIgnoreCase))
            ThemePreferenceChanged?.Invoke(_document.Preferences.Theme);

        if (prevIdleEnabled && !_document.IdleDim.Enabled && _isIdleDimmed)
        {
            _isIdleDimmed = false;
            ApplyEffectiveLighting();
        }

        var nightChanged = prevNightEnabled != _document.NightSchedule.Enabled
            || prevNightStart != _document.NightSchedule.StartHour
            || prevNightEnd != _document.NightSchedule.EndHour
            || prevNightBright != _document.NightSchedule.NightBrightnessLevel
            || prevNightProfile != _document.NightSchedule.NightProfileId;

        if (nightChanged)
            EvaluateNightSchedule(forceReapply: true);

        var winSyncChanged = prevWinSync != _document.WindowsSync.EnableWindowsSync
            || prevMirror != _document.WindowsSync.MirrorDynamicLightingSettings;

        if (winSyncChanged)
        {
            if (_document.WindowsSync.EnableWindowsSync)
                ApplyEffectiveLighting();
            else
                StopTransientHeartbeat();
        }

        var lockConfigChanged = prevCapsEnabled != _document.LockIndicators.EnableCapsLockIndicator
            || prevCapsColor != _document.LockIndicators.CapsLockColor
            || prevCapsKey != _document.LockIndicators.CapsLockKeyIndex
            || prevScrollEnabled != _document.LockIndicators.EnableScrollLockIndicator
            || prevScrollColor != _document.LockIndicators.ScrollLockColor
            || prevScrollKey != _document.LockIndicators.ScrollLockKeyIndex;

        if (lockConfigChanged)
        {
            if (ShouldUseContinuousZeroFlickerFrame || HasActiveLockIndicatorOverlay)
            {
                SendLiveCompositeFrame();
            }
            else if (_transientActive && !_document.WindowsSync.EnableWindowsSync)
            {
                StopTransientHeartbeat();
                ApplyEffectiveLighting();
            }
        }

        ScheduleDiskSave();
        UpdateTimerStates();
        UpdateAutomationBanner();
        NotifyTrayAndUi();

        if (_document.Updates.AutoCheckEnabled &&
            (!prevAutoUpdate || _document.Updates.GetClampedIntervalDays() < prevUpdateDays))
        {
            ScheduleDeferredUpdateCheck(3000);
        }
    }

    private void ApplyProfileById(string profileId)
    {
        var profile = _document.Profiles.FirstOrDefault(p => p.Id == profileId);
        if (profile is not null)
            ApplyProfile(profile);
    }

    private void ApplyProfile(SavedLightingProfile profile)
    {
        StopTransientHeartbeat();
        _document.WindowsSync.EnableWindowsSync = false;
        _document.ActiveState = profile.State.Clone();
        _hasUnsavedPerKeyChanges = false;
        ApplyManualStateToHardware();
        Log($"Applied profile '{profile.Name}'");
        NotifyTrayAndUi();
    }

    private void SyncWithWindowsNow()
    {
        _windowsSnapshot = DynamicLightingMapper.ReadCurrentSnapshot();
        _document.WindowsSync.EnableWindowsSync = true;
        ScheduleDiskSave();
        ApplyEffectiveLighting();
        NotifyTrayAndUi();
    }

    private void SwitchToManualMode()
    {
        _document.WindowsSync.EnableWindowsSync = false;
        StopTransientHeartbeat();
        ScheduleDiskSave();
        NotifyTrayAndUi();
    }

    // --- Lock Key Indicators (Zero-Flicker & Strictly Isolated) ---

    private bool HasActiveLockIndicatorOverlay =>
        (_document.LockIndicators.EnableCapsLockIndicator && _lastCapsState) ||
        (_document.LockIndicators.EnableScrollLockIndicator && _lastScrollState);

    private bool ShouldUseContinuousZeroFlickerFrame =>
        (_document.LockIndicators.EnableCapsLockIndicator || _document.LockIndicators.EnableScrollLockIndicator) &&
        !_document.ActiveState.RainbowColors &&
        (_document.ActiveState.Mode == Rk84LightMode.Steady || _document.ActiveState.Mode == Rk84LightMode.Custom);

    private void PollLockKeys()
    {
        var caps = LockKeyMonitor.IsCapsLockOn();
        var scroll = LockKeyMonitor.IsScrollLockOn();

        var capsChanged = caps != _lastCapsState;
        var scrollChanged = scroll != _lastScrollState;

        if (!capsChanged && !scrollChanged)
            return;

        _lastCapsState = caps;
        _lastScrollState = scroll;

        var enabledIndicatorChanged =
            (capsChanged && _document.LockIndicators.EnableCapsLockIndicator) ||
            (scrollChanged && _document.LockIndicators.EnableScrollLockIndicator);

        if (enabledIndicatorChanged)
        {
            if (ShouldUseContinuousZeroFlickerFrame || HasActiveLockIndicatorOverlay)
            {
                SendLiveCompositeFrame();
            }
            else if (_transientActive)
            {
                StopTransientHeartbeat();
                ApplyEffectiveLighting();
            }
        }

        if (_hasUiClient)
            PushSnapshot();
    }

    private void ApplyLockKeyColorsToFrame(Dictionary<int, RgbColor> frame)
    {
        if (_document.LockIndicators.EnableCapsLockIndicator && _lastCapsState)
            frame[_document.LockIndicators.CapsLockKeyIndex] = _document.LockIndicators.CapsLockColor;

        if (_document.LockIndicators.EnableScrollLockIndicator && _lastScrollState)
            frame[_document.LockIndicators.ScrollLockKeyIndex] = _document.LockIndicators.ScrollLockColor;
    }

    private Dictionary<int, RgbColor> BuildBaseKeyFrame()
    {
        var state = _document.ActiveState;
        var frame = new Dictionary<int, RgbColor>(Rk84KeyMap.Keys.Count);

        if (state.Mode == Rk84LightMode.Custom)
        {
            foreach (var k in Rk84KeyMap.Keys)
            {
                var col = state.PerKeyColors.TryGetValue(k.BufferIndex, out var c) ? c : RgbColor.Black;
                frame[k.BufferIndex] = state.Enabled ? col : RgbColor.Black;
            }
        }
        else if (!state.Enabled)
        {
            foreach (var k in Rk84KeyMap.Keys)
                frame[k.BufferIndex] = RgbColor.Black;
        }
        else if (state.RainbowColors)
        {
            foreach (var k in Rk84KeyMap.Keys)
            {
                var hue = (k.X / Rk84KeyMap.TotalUnitsWidth) * 300.0;
                frame[k.BufferIndex] = HsvToRgb(hue, 0.85, 1.0);
            }
        }
        else
        {
            var col = state.SolidColor;
            foreach (var k in Rk84KeyMap.Keys)
                frame[k.BufferIndex] = col;
        }

        return frame;
    }

    private Dictionary<int, RgbColor> BuildLiveDeckColors()
    {
        var frame = BuildBaseKeyFrame();
        var scale = _document.ActiveState.Enabled ? Math.Clamp(_document.ActiveState.Brightness / 5.0, 0.18, 1.0) : 0.0;
        if (scale < 0.999)
        {
            foreach (var key in frame.Keys.ToList())
                frame[key] = frame[key].Scale(scale);
        }

        ApplyLockKeyColorsToFrame(frame);
        return frame;
    }

    private void SendLiveCompositeFrame()
    {
        if (_isLocked || _isSuspended || _isIdleDimmed || _activeDevice is null)
            return;

        var frame = BuildBaseKeyFrame();
        var scale = _document.ActiveState.Enabled ? Math.Clamp(_document.ActiveState.Brightness / 5.0, 0.2, 1.0) : 0.0;
        if (scale < 0.999)
        {
            foreach (var key in frame.Keys.ToList())
                frame[key] = frame[key].Scale(scale);
        }

        ApplyLockKeyColorsToFrame(frame);

        _lastTransientFrame = frame;
        _lastTransientScale = 1.0;

        var res = _hidService.SendTransientPerKey(_activeDevice, frame, 1.0);
        if (res.Success)
        {
            _transientActive = true;
            _transientHeartbeatTimer.Change(1500, 1500);
        }
    }

    private void ReapplyLockKeyOverlayIfNeeded()
    {
        if (ShouldUseContinuousZeroFlickerFrame || HasActiveLockIndicatorOverlay)
            SendLiveCompositeFrame();
    }

    private void SendTransientHeartbeat()
    {
        if (!_transientActive || _isLocked || _isSuspended || _isIdleDimmed || _activeDevice is null)
        {
            StopTransientHeartbeat();
            return;
        }

        _hidService.SendTransientPerKey(_activeDevice, _lastTransientFrame, _lastTransientScale);
    }

    private void StopTransientHeartbeat()
    {
        _transientActive = false;
        _transientHeartbeatTimer.Change(Timeout.Infinite, Timeout.Infinite);
    }

    // --- Windows Sync / Lock / Sleep ---

    private void HandleWindowsSnapshotChanged(DynamicLightingSnapshot snap)
    {
        var transparencyChanged = _windowsSnapshot.TransparencyEnabled != snap.TransparencyEnabled;
        var themeChanged = _windowsSnapshot.AppsUseLightTheme != snap.AppsUseLightTheme;
        _windowsSnapshot = snap;

        if ((_document.Preferences.Theme == "System" && themeChanged) || transparencyChanged)
            ThemePreferenceChanged?.Invoke(_document.Preferences.Theme);

        if (IsConnected && _document.WindowsSync.EnableWindowsSync && !_isLocked && !_isSuspended && !_isIdleDimmed)
            ApplyEffectiveLighting();
        else if (_hasUiClient)
            PushSnapshot();
    }

    private void HandleSessionLock(bool locked)
    {
        if (!_document.WindowsSync.TurnOffOnLock) return;
        _isLocked = locked;

        if (locked)
        {
            ApplyDimOverride(_document.WindowsSync.LockBrightnessLevel, "PC locked");
        }
        else
        {
            Log("PC unlocked — restoring keyboard lighting");
            ApplyEffectiveLighting();
        }
    }

    private void HandleSystemSleep(bool sleeping)
    {
        if (!sleeping)
            ScheduleDeferredUpdateCheck(10_000);

        if (!_document.WindowsSync.TurnOffOnSleep) return;
        _isSuspended = sleeping;

        if (sleeping)
        {
            ApplyDimOverride(0, "PC sleeping");
        }
        else
        {
            Log("PC resumed — restoring keyboard lighting");
            ApplyEffectiveLighting();
        }
    }

    // --- Automations ---

    private void TickAutomations()
    {
        if (_isLocked || _isSuspended) return;

        // 1. Idle Auto-Dim
        if (_document.IdleDim.Enabled)
        {
            var idle = IdleTimeMonitor.GetSystemIdleTime();
            var threshold = TimeSpan.FromMinutes(Math.Clamp(_document.IdleDim.IdleMinutes, 1, 60));
            if (!_isIdleDimmed && idle >= threshold)
            {
                _isIdleDimmed = true;
                ApplyDimOverride(_document.IdleDim.IdleBrightnessLevel, $"Idle for {_document.IdleDim.IdleMinutes}m");
                UpdateAutomationBanner();
                NotifyTrayAndUi();
                return;
            }
            if (_isIdleDimmed && idle < TimeSpan.FromSeconds(3))
            {
                _isIdleDimmed = false;
                Log("Input detected — restoring lighting from idle dim");
                ApplyEffectiveLighting();
                UpdateAutomationBanner();
                NotifyTrayAndUi();
            }
        }

        if (_isIdleDimmed) return;

        // 2. Per-App Auto-Profiles
        if (_document.AppRules.Count > 0)
        {
            var activeProc = ForegroundAppMonitor.GetActiveProcessName();
            var matched = string.IsNullOrWhiteSpace(activeProc)
                ? null
                : _document.AppRules.FirstOrDefault(r =>
                    r.Enabled && string.Equals(r.ProcessName, activeProc, StringComparison.OrdinalIgnoreCase));

            if (matched is not null && matched.Id != _activeAppRuleId)
            {
                var targetProfile = _document.Profiles.FirstOrDefault(p => p.Id == matched.ProfileId);
                if (targetProfile is not null)
                {
                    if (_activeAppRuleId is null)
                    {
                        _stateBeforeAppRule = _document.ActiveState.Clone();
                        _windowsSyncBeforeAppRule = _document.WindowsSync.EnableWindowsSync;
                    }
                    _activeAppRuleId = matched.Id;
                    ApplyProfileStateTransiently(targetProfile.State, $"App rule: {matched.ProcessName} -> {targetProfile.Name}");
                    UpdateAutomationBanner();
                    NotifyTrayAndUi();
                }
            }
            else if (matched is null && _activeAppRuleId is not null)
            {
                _activeAppRuleId = null;
                if (_windowsSyncBeforeAppRule)
                {
                    _document.WindowsSync.EnableWindowsSync = true;
                    ApplyEffectiveLighting();
                }
                else if (_stateBeforeAppRule is not null)
                {
                    ApplyProfileStateTransiently(_stateBeforeAppRule, "Restored lighting after leaving app");
                }
                _stateBeforeAppRule = null;
                UpdateAutomationBanner();
                NotifyTrayAndUi();
            }
        }

        // 3. Night Schedule
        EvaluateNightSchedule(forceReapply: false);
    }

    private void EvaluateNightSchedule(bool forceReapply)
    {
        var ns = _document.NightSchedule;
        var shouldBeNight = ns.Enabled &&
                            NightScheduleEvaluator.IsWithinSchedule(DateTime.Now.TimeOfDay, ns.StartHour, ns.EndHour);

        if (shouldBeNight == _isNightActive && !forceReapply)
            return;

        _isNightActive = shouldBeNight;
        UpdateAutomationBanner();

        if (!_isLocked && !_isSuspended && !_isIdleDimmed && _activeAppRuleId is null)
            ApplyEffectiveLighting();
    }

    private void UpdateAutomationBanner()
    {
        var parts = new List<string>();
        if (_isIdleDimmed)
            parts.Add($"Idle dim ({DimLabels[Math.Clamp(_document.IdleDim.IdleBrightnessLevel, 0, 2)]})");
        if (_activeAppRuleId is not null)
        {
            var rule = _document.AppRules.FirstOrDefault(r => r.Id == _activeAppRuleId);
            if (rule is not null) parts.Add($"App profile active ({rule.ProcessName})");
        }
        if (_isNightActive)
            parts.Add($"Night schedule active ({_document.NightSchedule.StartHour:D2}:00–{_document.NightSchedule.EndHour:D2}:00)");
        if (IsKeyBlockerLocked)
        {
            var keys = GetBlockedKeyNames();
            if (!string.IsNullOrEmpty(keys))
                parts.Add($"Keys blocked ({keys})");
        }

        ActiveAutomationBanner = string.Join(" · ", parts);
    }

    // --- Effective Lighting Pipeline ---

    private void ApplyEffectiveLighting()
    {
        if (_isLocked || _isSuspended || _isIdleDimmed) return;

        if (_isNightActive && !string.IsNullOrWhiteSpace(_document.NightSchedule.NightProfileId))
        {
            var nightProfile = _document.Profiles.FirstOrDefault(p => p.Id == _document.NightSchedule.NightProfileId);
            if (nightProfile is not null)
            {
                var nightState = nightProfile.State.Clone();
                nightState.Brightness = Math.Min(nightState.Brightness, Math.Clamp(_document.NightSchedule.NightBrightnessLevel, 0, 5));
                nightState.Enabled = nightState.Brightness > 0;
                ApplyProfileStateTransiently(nightState, $"Night schedule · {nightProfile.Name}");
                NotifyTrayAndUi();
                return;
            }
        }

        if (_document.WindowsSync.EnableWindowsSync)
            ApplyWindowsSyncToHardware();
        else
            ApplyManualStateToHardware();
    }

    private void ApplyWindowsSyncToHardware()
    {
        var mapped = DynamicLightingMapper.MapToRk84State(
            _windowsSnapshot,
            accentColorOnly: !_document.WindowsSync.MirrorDynamicLightingSettings,
            sleepLevel: _document.ActiveState.Sleep);

        if (_isNightActive)
        {
            mapped.Brightness = Math.Min(mapped.Brightness, Math.Clamp(_document.NightSchedule.NightBrightnessLevel, 0, 5));
            mapped.Enabled = mapped.Enabled && mapped.Brightness > 0;
        }

        var preservedPerKey = _document.ActiveState.PerKeyColors;
        _document.ActiveState = mapped.Clone();
        _document.ActiveState.PerKeyColors = preservedPerKey;

        if (_activeDevice is null)
        {
            LastSendStatus = "Windows Sync ready — waiting for USB-C";
            NotifyTrayAndUi();
            return;
        }

        if ((mapped.Mode == Rk84LightMode.Steady && !mapped.RainbowColors)
            || ShouldUseContinuousZeroFlickerFrame
            || HasActiveLockIndicatorOverlay)
        {
            SendLiveCompositeFrame();
            LastSendStatus = $"Synced · {mapped.SolidColor.ToHex()} · {mapped.Brightness * 20}%";
            Log($"Windows Sync (live frame): {mapped.SolidColor.ToHex()} @ {mapped.Brightness * 20}%");
        }
        else
        {
            StopTransientHeartbeat();
            var res = _hidService.SendLightingState(_activeDevice, mapped);
            if (res.Success)
            {
                LastSendStatus = $"Synced · {mapped.Mode} · {mapped.SolidColor.ToHex()}";
                Log($"Windows Sync: {mapped.Mode}, Bright={mapped.Brightness}/5, Color={mapped.SolidColor.ToHex()}");
            }
            else
            {
                LastSendStatus = $"HID error: {res.ErrorMessage}";
                Log($"Error: {res.ErrorMessage}");
            }
        }

        NotifyTrayAndUi();
    }

    private void ApplyManualStateToHardware()
    {
        ScheduleDiskSave();

        var effective = _document.ActiveState.Clone();
        if (_isNightActive)
        {
            effective.Brightness = Math.Min(effective.Brightness, Math.Clamp(_document.NightSchedule.NightBrightnessLevel, 0, 5));
            effective.Enabled = effective.Enabled && effective.Brightness > 0;
        }

        if (_activeDevice is null)
        {
            LastSendStatus = "Saved locally — connect USB-C to apply";
            NotifyTrayAndUi();
            return;
        }

        var result = _hidService.SendLightingState(_activeDevice, effective);
        if (result.Success)
        {
            var modeName = Rk84Protocol.AllModes.FirstOrDefault(m => m.Mode == effective.Mode)?.Name ?? effective.Mode.ToString();
            LastSendStatus = $"Applied {modeName} ({result.PacketsSent} pkt)";
            Log($"Applied: {modeName}, Bright={effective.Brightness}/5, Color={effective.SolidColor.ToHex()}");
            ReapplyLockKeyOverlayIfNeeded();
        }
        else
        {
            LastSendStatus = $"HID error: {result.ErrorMessage}";
            Log($"Error: {result.ErrorMessage}");
        }

        NotifyTrayAndUi();
    }

    private void ApplyProfileStateTransiently(Rk84LightingState target, string reason)
    {
        var preservedPerKey = target.PerKeyColors.Count > 0 ? target.PerKeyColors : _document.ActiveState.PerKeyColors;
        _document.ActiveState = target.Clone();
        _document.ActiveState.PerKeyColors = new Dictionary<int, RgbColor>(preservedPerKey);

        if (_activeDevice is not null)
        {
            var res = _hidService.SendLightingState(_activeDevice, target);
            if (res.Success)
            {
                LastSendStatus = reason;
                Log(reason);
                ReapplyLockKeyOverlayIfNeeded();
            }
        }
    }

    private void ApplyDimOverride(int targetBrightness, string reason)
    {
        StopTransientHeartbeat();
        if (_activeDevice is null) return;

        var dimState = _document.ActiveState.Clone();
        dimState.Brightness = Math.Clamp(targetBrightness, 0, 5);
        dimState.Enabled = dimState.Brightness > 0;
        _hidService.SendLightingState(_activeDevice, dimState);
        LastSendStatus = $"{reason} · {dimState.Brightness * 20}%";
        Log($"{reason} -> brightness {dimState.Brightness * 20}%");
    }

    private void HandleEnergySaverChanged(bool active)
    {
        if (_isEnergySaverActive == active)
            return;

        _isEnergySaverActive = active;
        Log(active ? "Windows Energy Saver ON — entering low-power mode" : "Windows Energy Saver OFF — restoring normal power mode");
        UpdateTimerStates();
        UpdatePowerState(trimWorkingSet: active);
        if (_hasUiClient)
            PushSnapshot();
    }

    // --- Timers, Power & Coalesced Disk Persistence ---

    private void UpdateTimerStates()
    {
        var needLockTimer = _hasUiClient ||
                            (IsConnected && (_document.LockIndicators.EnableCapsLockIndicator || _document.LockIndicators.EnableScrollLockIndicator));
        var desiredLockInterval = needLockTimer ? (_isEnergySaverActive ? 400 : 120) : 0;
        if (desiredLockInterval != _lockTimerIntervalMs)
        {
            _lockTimerIntervalMs = desiredLockInterval;
            if (desiredLockInterval > 0)
                _lockKeyTimer.Change(desiredLockInterval, desiredLockInterval);
            else
                _lockKeyTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        var needAutomationTimer = IsConnected &&
                                  (_document.IdleDim.Enabled || _document.NightSchedule.Enabled || _document.AppRules.Count > 0);
        var desiredAutoInterval = needAutomationTimer ? (_isEnergySaverActive ? 2500 : 800) : 0;
        if (desiredAutoInterval != _automationTimerIntervalMs)
        {
            _automationTimerIntervalMs = desiredAutoInterval;
            if (desiredAutoInterval > 0)
                _automationTimer.Change(desiredAutoInterval, desiredAutoInterval);
            else
                _automationTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void UpdatePowerState(bool trimWorkingSet)
    {
        if (_isEnergySaverActive)
        {
            // Windows Energy Saver: EcoQoS (execution speed + ignore timer resolution) + Idle priority
            ProcessPowerHelper.SetEcoStandby(
                enableEcoMode: true,
                trimWorkingSet: trimWorkingSet,
                idlePriority: true,
                ignoreTimerResolution: true);
        }
        else if (!IsConnected)
        {
            // Deep standby: EcoQoS Efficiency Mode + Idle priority class
            ProcessPowerHelper.SetEcoStandby(
                enableEcoMode: true,
                trimWorkingSet: trimWorkingSet,
                idlePriority: true,
                ignoreTimerResolution: true);
        }
        else if (!_hasUiClient)
        {
            // Headless background operation: EcoQoS E-core scheduling with Normal priority for crisp hotkey/key-blocker response
            ProcessPowerHelper.SetEcoStandby(
                enableEcoMode: true,
                trimWorkingSet: trimWorkingSet,
                idlePriority: false,
                ignoreTimerResolution: false);
        }
        else
        {
            // Active UI interaction: full responsiveness
            ProcessPowerHelper.SetEcoStandby(
                enableEcoMode: false,
                trimWorkingSet: false,
                idlePriority: false,
                ignoreTimerResolution: true);
        }
    }

    private void TrimIfBackgroundIdle()
    {
        if (_disposed || (_hasUiClient && !_isEnergySaverActive)) return;
        UpdatePowerState(trimWorkingSet: true);
    }

    private void ScheduleDiskSave(bool immediate = false)
    {
        _dirtyDiskSave = true;
        if (immediate)
        {
            _diskSaveDebounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            FlushDiskSave();
        }
        else
        {
            _diskSaveDebounceTimer.Change(_isEnergySaverActive ? 1500 : 400, Timeout.Infinite);
        }
    }

    public void FlushDiskSave()
    {
        if (!_dirtyDiskSave) return;
        _dirtyDiskSave = false;
        try
        {
            _store.Save(_document);
        }
        catch { }
    }

    private void ApplyKeyBlockerFromDocument()
    {
        _keyBlocker.SetBlockedKeys(_document.KeyBlocker.BlockedVirtualKeys);
        _keyBlocker.SetActive(IsKeyBlockerLocked);
    }

    private string GetBlockedKeyNames()
    {
        var set = new HashSet<int>(_document.KeyBlocker.BlockedVirtualKeys);
        return string.Join(", ", KeyBlockerService.SupportedKeys.Where(k => set.Contains(k.VirtualKeyCode)).Select(k => k.Label));
    }

    private void NotifyTrayAndUi()
    {
        TrayStateChanged?.Invoke();
        if (_hasUiClient)
            PushSnapshot();
    }

    private void PushSnapshot()
    {
        if (_disposed || !_hasUiClient) return;
        SnapshotUpdated?.Invoke(BuildSnapshot());
    }

    private void PostSafe(Action action)
    {
        if (_disposed) return;
        try { _postToOwnerThread(action); } catch { }
    }

    private void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _diagnosticLogs.Insert(0, line);
        while (_diagnosticLogs.Count > 35)
            _diagnosticLogs.RemoveAt(_diagnosticLogs.Count - 1);
    }

    private static RgbColor HsvToRgb(double h, double s, double v)
    {
        h %= 360;
        if (h < 0) h += 360;
        var c = v * s;
        var x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        var m = v - c;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };
        return new RgbColor(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _transientHeartbeatTimer.Dispose();
        _lockKeyTimer.Dispose();
        _automationTimer.Dispose();
        _diskSaveDebounceTimer.Dispose();
        _usbDebounceTimer.Dispose();
        _idleTrimTimer.Dispose();
        _updateCheckTimer.Dispose();
        _deferredUpdateCheckTimer.Dispose();

        try { _updateCheckCts?.Cancel(); } catch { }
        try { _updateCheckCts?.Dispose(); } catch { }
        try { _updateDownloadCts?.Cancel(); } catch { }
        try { _updateDownloadCts?.Dispose(); } catch { }

        FlushDiskSave();
        _updateService.Dispose();
        _networkConnectivity.Dispose();
        _keyBlocker.Dispose();
        _energySaverMonitor.Dispose();
        _windowsWatcher.Dispose();
    }

    // --- Background GitHub Release Updates ---

    private void ScheduleDeferredUpdateCheck(int delayMs)
    {
        if (_disposed || !_document.Updates.AutoCheckEnabled) return;
        _deferredUpdateCheckTimer.Change(delayMs, Timeout.Infinite);
    }

    private void CheckForUpdatesIfDue()
    {
        if (_disposed || _isUpdateCheckRunning || _isUpdateDownloadRunning)
            return;

        if (!GitHubUpdateService.IsCheckDue(_document.Updates, DateTime.UtcNow))
            return;

        StartUpdateCheck(isManual: false);
    }

    private void StartUpdateCheck(bool isManual)
    {
        if (_disposed || _isUpdateCheckRunning || _isUpdateDownloadRunning)
            return;

        _isUpdateCheckRunning = true;
        _updateCheckCts?.Dispose();
        _updateCheckCts = new CancellationTokenSource();
        var ct = _updateCheckCts.Token;

        var optionsCopy = new UpdateOptions
        {
            AutoCheckEnabled = _document.Updates.AutoCheckEnabled,
            CheckIntervalDays = _document.Updates.GetClampedIntervalDays(),
            LastCheckedUtc = _document.Updates.LastCheckedUtc,
            LastETag = _document.Updates.LastETag,
            SkippedVersion = _document.Updates.SkippedVersion,
            LastNotifiedVersion = _document.Updates.LastNotifiedVersion
        };

        if (isManual)
        {
            _updateStatus.State = UpdateState.Checking;
            _updateStatus.StatusMessage = "Checking GitHub Releases…";
            _updateStatus.ErrorMessage = string.Empty;
            PushSnapshot();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await _updateService.CheckForUpdateAsync(optionsCopy, isManual, ct).ConfigureAwait(false);
                PostSafe(() => HandleUpdateCheckCompleted(result, isManual));
            }
            catch (OperationCanceledException)
            {
                PostSafe(() => { _isUpdateCheckRunning = false; });
            }
            catch (Exception ex)
            {
                PostSafe(() =>
                {
                    _isUpdateCheckRunning = false;
                    Log($"Update check error: {ex.Message}");
                    if (isManual)
                    {
                        _updateStatus.State = UpdateState.Error;
                        _updateStatus.StatusMessage = "Couldn't check for updates right now.";
                        _updateStatus.ErrorMessage = _updateStatus.StatusMessage;
                        PushSnapshot();
                    }
                });
            }
        }, ct);
    }

    private void HandleUpdateCheckCompleted(UpdateCheckResult result, bool isManual)
    {
        _isUpdateCheckRunning = false;
        if (_disposed) return;

        switch (result.Outcome)
        {
            case UpdateCheckOutcome.Offline:
                // Never error and never advance LastCheckedUtc when offline so background check retries when online
                if (isManual)
                {
                    _updateStatus.State = UpdateState.Offline;
                    _updateStatus.StatusMessage = result.Message;
                    _updateStatus.ErrorMessage = string.Empty;
                    PushSnapshot();
                }
                else
                {
                    Log("Skipped background update check (offline)");
                }
                break;

            case UpdateCheckOutcome.NotModified:
                _document.Updates.LastCheckedUtc = DateTime.UtcNow;
                _updateStatus.LastCheckedUtc = _document.Updates.LastCheckedUtc;
                if (_updateStatus.AvailableRelease is not null &&
                    SemVerComparer.IsNewerStableRelease(_updateService.CurrentVersion, _updateStatus.AvailableRelease.TagName))
                {
                    _updateStatus.State = UpdateState.UpdateAvailable;
                    _updateStatus.StatusMessage = $"Update v{_updateStatus.AvailableRelease.Version} available";
                }
                else
                {
                    _updateStatus.State = UpdateState.UpToDate;
                    _updateStatus.StatusMessage = $"You're up to date (v{_updateService.CurrentVersion}).";
                }
                _updateStatus.ErrorMessage = string.Empty;
                ScheduleDiskSave();
                if (isManual || _hasUiClient)
                    PushSnapshot();
                break;

            case UpdateCheckOutcome.UpToDate:
                _document.Updates.LastCheckedUtc = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(result.ETag))
                    _document.Updates.LastETag = result.ETag;
                _updateStatus.LastCheckedUtc = _document.Updates.LastCheckedUtc;
                _updateStatus.State = UpdateState.UpToDate;
                _updateStatus.AvailableRelease = null;
                _updateStatus.StatusMessage = result.Message;
                _updateStatus.ErrorMessage = string.Empty;
                _updateStatus.IsBannerDismissed = false;
                ScheduleDiskSave();
                Log($"Update check: {result.Message}");
                NotifyTrayAndUi();
                break;

            case UpdateCheckOutcome.UpdateAvailable when result.Release is not null:
                _document.Updates.LastCheckedUtc = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(result.ETag))
                    _document.Updates.LastETag = result.ETag;
                _updateStatus.LastCheckedUtc = _document.Updates.LastCheckedUtc;
                _updateStatus.AvailableRelease = result.Release;
                _updateStatus.ErrorMessage = string.Empty;

                var isSkipped = !isManual &&
                    string.Equals(_document.Updates.SkippedVersion, result.Release.Version, StringComparison.OrdinalIgnoreCase);

                if (isSkipped)
                {
                    _updateStatus.State = UpdateState.Idle;
                    _updateStatus.StatusMessage = $"v{result.Release.Version} skipped";
                    _updateStatus.IsBannerDismissed = true;
                }
                else
                {
                    _updateStatus.State = UpdateState.UpdateAvailable;
                    _updateStatus.StatusMessage = $"Update v{result.Release.Version} available";
                    _updateStatus.IsBannerDismissed = false;

                    if (isManual)
                        _document.Updates.SkippedVersion = null;

                    if (!isManual &&
                        !string.Equals(_document.Updates.LastNotifiedVersion, result.Release.Version, StringComparison.OrdinalIgnoreCase))
                    {
                        _document.Updates.LastNotifiedVersion = result.Release.Version;
                        UpdateAvailableNotificationRequested?.Invoke(result.Release.Clone());
                    }
                }

                ScheduleDiskSave();
                Log($"Update available: v{result.Release.Version}");
                NotifyTrayAndUi();
                break;

            case UpdateCheckOutcome.Error:
                Log($"Update check failed: {result.Message}");
                if (isManual)
                {
                    _updateStatus.State = UpdateState.Error;
                    _updateStatus.StatusMessage = result.Message;
                    _updateStatus.ErrorMessage = result.Message;
                    PushSnapshot();
                }
                break;
        }
    }

    private void StartDownloadAndInstallUpdate()
    {
        if (_disposed || _isUpdateDownloadRunning)
            return;

        var release = _updateStatus.AvailableRelease?.Clone();
        if (release is null)
            return;

        _isUpdateDownloadRunning = true;
        _updateDownloadCts?.Dispose();
        _updateDownloadCts = new CancellationTokenSource();
        var ct = _updateDownloadCts.Token;
        var mode = _updateStatus.InstallMode;

        _updateStatus.State = UpdateState.Downloading;
        _updateStatus.DownloadProgressPercent = 0;
        _updateStatus.BytesDownloaded = 0;
        _updateStatus.TotalBytes = release.SelectAsset(mode).SizeBytes;
        _updateStatus.BytesPerSecond = 0;
        _updateStatus.StatusMessage = $"Downloading RK84 Lighting v{release.Version}…";
        _updateStatus.ErrorMessage = string.Empty;
        PushSnapshot();

        var progress = new Progress<UpdateDownloadProgress>(p => PostSafe(() =>
        {
            if (!_isUpdateDownloadRunning || _disposed) return;
            _updateStatus.State = UpdateState.Downloading;
            _updateStatus.BytesDownloaded = p.BytesDownloaded;
            _updateStatus.TotalBytes = p.TotalBytes;
            _updateStatus.DownloadProgressPercent = p.Percent;
            _updateStatus.BytesPerSecond = p.BytesPerSecond;
            PushSnapshot();
        }));

        _ = Task.Run(async () =>
        {
            try
            {
                var verifiedPath = await _updateService.DownloadAndVerifyUpdateAsync(
                    release,
                    mode,
                    progress,
                    onVerifying: () => PostSafe(() =>
                    {
                        if (!_isUpdateDownloadRunning || _disposed) return;
                        _updateStatus.State = UpdateState.Verifying;
                        _updateStatus.DownloadProgressPercent = 100;
                        _updateStatus.StatusMessage = "Verifying SHA-256 checksum…";
                        PushSnapshot();
                    }),
                    ct).ConfigureAwait(false);

                PostSafe(() =>
                {
                    if (_disposed) return;
                    _updateStatus.State = UpdateState.Installing;
                    _updateStatus.StatusMessage = "Launching updater…";
                    PushSnapshot();

                    try
                    {
                        FlushDiskSave();
                        UpdateApplier.LaunchUpdateHandoff(verifiedPath, mode, Environment.ProcessId);
                        Log($"Launched updater for v{release.Version} ({mode})");
                        _isUpdateDownloadRunning = false;
                        ShutdownRequested?.Invoke();
                    }
                    catch (Exception launchEx)
                    {
                        _isUpdateDownloadRunning = false;
                        _updateStatus.State = UpdateState.UpdateAvailable;
                        _updateStatus.StatusMessage = $"Update v{release.Version} available";
                        _updateStatus.ErrorMessage = $"Failed to launch installer: {launchEx.Message}";
                        Log($"Updater launch failed: {launchEx.Message}");
                        PushSnapshot();
                    }
                });
            }
            catch (OperationCanceledException)
            {
                PostSafe(() =>
                {
                    _isUpdateDownloadRunning = false;
                    _updateStatus.State = UpdateState.UpdateAvailable;
                    _updateStatus.DownloadProgressPercent = 0;
                    _updateStatus.BytesDownloaded = 0;
                    _updateStatus.StatusMessage = $"Update v{release.Version} available";
                    _updateStatus.ErrorMessage = "Download canceled.";
                    PushSnapshot();
                });
            }
            catch (Exception ex)
            {
                PostSafe(() =>
                {
                    _isUpdateDownloadRunning = false;
                    _updateStatus.State = UpdateState.UpdateAvailable;
                    _updateStatus.DownloadProgressPercent = 0;
                    _updateStatus.BytesDownloaded = 0;
                    _updateStatus.StatusMessage = $"Update v{release.Version} available";
                    _updateStatus.ErrorMessage = ex.Message;
                    Log($"Update download failed: {ex.Message}");
                    PushSnapshot();
                });
            }
        }, ct);
    }

    private void CancelUpdateDownload()
    {
        if (!_isUpdateDownloadRunning) return;
        try { _updateDownloadCts?.Cancel(); } catch { }
    }

    private void SkipAvailableUpdateVersion()
    {
        var ver = _updateStatus.AvailableRelease?.Version;
        if (string.IsNullOrWhiteSpace(ver)) return;

        _document.Updates.SkippedVersion = ver;
        _updateStatus.State = UpdateState.Idle;
        _updateStatus.StatusMessage = $"v{ver} skipped";
        _updateStatus.IsBannerDismissed = true;
        _updateStatus.ErrorMessage = string.Empty;
        ScheduleDiskSave();
        NotifyTrayAndUi();
    }
}
