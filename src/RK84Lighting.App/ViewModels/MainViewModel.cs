using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using RK84Lighting.App.Services;
using RK84Lighting.Core.Automation;
using RK84Lighting.Core.Hid;
using RK84Lighting.Core.Ipc;
using RK84Lighting.Core.Layout;
using RK84Lighting.Core.Models;
using RK84Lighting.Core.Storage;
using RK84Lighting.Core.Updates;
using RK84Lighting.Core.WindowsSync;

namespace RK84Lighting.App.ViewModels;

public enum PerKeyTool
{
    Paint,
    Erase,
    Eyedropper
}

public sealed partial class BlockableKeyItemViewModel : ObservableObject
{
    public int VirtualKeyCode { get; }
    public string Label { get; }
    public string Description { get; }

    [ObservableProperty] private bool _isSelected;

    public Action? SelectionChangedCallback { get; set; }

    public BlockableKeyItemViewModel(BlockableKeyOption option, bool selected)
    {
        VirtualKeyCode = option.VirtualKeyCode;
        Label = option.Label;
        Description = option.Description;
        _isSelected = selected;
    }

    partial void OnIsSelectedChanged(bool value) => SelectionChangedCallback?.Invoke();
}

/// <summary>
/// Lean UI-process ViewModel connected to the isolated headless RK84 Service process via Named Pipe IPC.
/// Runs zero hardware timers, zero registry watchers, and zero keyboard hooks in the UI process.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly AppStateStore _store = new();
    private readonly IpcPipeClient _ipcClient;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _applyDebounceTimer;

    private AppStateDocument _document;
    private bool _isInitializing = true;
    private bool _suppressSend;
    private bool _perKeyCapsInitialized;
    private bool _startWithWindowsChecked;

    // --- Device State ---
    [ObservableProperty] private Rk84DeviceInfo? _activeDevice;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private string _connectionTitle = "RK84N RGB";
    [ObservableProperty] private string _connectionSubtitle = "Connecting to background service...";
    [ObservableProperty] private string _lastSendStatus = "Ready";

    public ObservableCollection<Rk84DeviceInfo> DetectedDevices { get; } = new();
    public ObservableCollection<string> DiagnosticLogs { get; } = new();

    // --- Live Home Preview Deck (mirrors physical keyboard + Caps/ScrLk indicators) ---
    public ObservableCollection<KeyCapViewModel> LiveDeckKeyCaps { get; } = new();

    // --- Lighting Controls ---
    public IReadOnlyList<Rk84ModeInfo> Modes => Rk84Protocol.AllModes;
    public IReadOnlyList<Rk84KeyDefinition> AllKeys => Rk84KeyMap.Keys;

    public IReadOnlyList<string> SleepLabels { get; } = new[]
    {
        "1 minute",
        "5 minutes",
        "10 minutes",
        "30 minutes",
        "Never"
    };

    public IReadOnlyList<string> DimBrightnessOptions { get; } = new[]
    {
        "Off (0%)",
        "Dim (20%)",
        "Low (40%)"
    };

    public IReadOnlyList<string> CuratedPaletteHex { get; } = new[]
    {
        "#0078D4", "#00B7C3", "#10893E", "#FFB900", "#F7630C", "#E81123",
        "#B146C2", "#E3008C", "#FFFFFF", "#FFC482", "#744DA9", "#00CC6A"
    };

    public IReadOnlyList<string> HourLabels { get; } = Enumerable.Range(0, 24)
        .Select(h => $"{h:D2}:00")
        .ToList();

    [ObservableProperty] private bool _lightingEnabled = true;
    [ObservableProperty] private Rk84ModeInfo _selectedMode = Rk84Protocol.AllModes[0];
    [ObservableProperty] private int _brightness = 5;
    [ObservableProperty] private int _speed = 3;
    [ObservableProperty] private int _sleepIndex = 4;
    [ObservableProperty] private bool _rainbowColors;
    [ObservableProperty] private int _red = 0;
    [ObservableProperty] private int _green = 120;
    [ObservableProperty] private int _blue = 212;
    [ObservableProperty] private string _hexColor = "#0078D4";

    public RgbColor CurrentSolidColor => new((byte)Math.Clamp(Red, 0, 255), (byte)Math.Clamp(Green, 0, 255), (byte)Math.Clamp(Blue, 0, 255));
    public string BrightnessDisplay => $"{Brightness * 20}%";
    public bool ShowColorControls => SelectedMode.SupportsColor && !RainbowColors;
    public bool ShowSpeedControls => SelectedMode.SupportsSpeed;
    public bool ShowRainbowToggle => SelectedMode.SupportsColor;

    // --- Per-Key Studio ---
    public ObservableCollection<KeyCapViewModel> KeyCaps { get; } = new();
    [ObservableProperty] private int _brushRed = 0;
    [ObservableProperty] private int _brushGreen = 183;
    [ObservableProperty] private int _brushBlue = 195;
    [ObservableProperty] private string _brushHex = "#00B7C3";
    [ObservableProperty] private PerKeyTool _activeTool = PerKeyTool.Paint;
    [ObservableProperty] private bool _livePreviewPerKey = true;
    [ObservableProperty] private bool _hasUnsavedPerKeyChanges;

    public RgbColor CurrentBrushColor => new((byte)Math.Clamp(BrushRed, 0, 255), (byte)Math.Clamp(BrushGreen, 0, 255), (byte)Math.Clamp(BrushBlue, 0, 255));
    public bool IsPaintTool => ActiveTool == PerKeyTool.Paint;
    public bool IsEraseTool => ActiveTool == PerKeyTool.Erase;
    public bool IsEyedropperTool => ActiveTool == PerKeyTool.Eyedropper;

    // --- Windows 11 Integration ---
    [ObservableProperty] private bool _enableWindowsSync = true;
    [ObservableProperty] private bool _mirrorDynamicLightingSettings = true;
    [ObservableProperty] private bool _turnOffOnLock = true;
    [ObservableProperty] private int _lockBrightnessLevel;
    [ObservableProperty] private bool _turnOffOnSleep = true;
    [ObservableProperty] private DynamicLightingSnapshot _windowsSnapshot;
    [ObservableProperty] private string _windowsSyncSummary = "Reading Windows 11 Dynamic Lighting";
    [ObservableProperty] private string _windowsAccentHex = "#0078D4";

    public int SyncModeIndex
    {
        get => MirrorDynamicLightingSettings ? 0 : 1;
        set
        {
            var mirror = value == 0;
            if (MirrorDynamicLightingSettings != mirror)
            {
                MirrorDynamicLightingSettings = mirror;
                OnPropertyChanged();
            }
        }
    }

    // --- Lock Key Visual Indicators ---
    [ObservableProperty] private bool _enableCapsLockIndicator = true;
    [ObservableProperty] private string _capsLockColorHex = "#FFB900";
    [ObservableProperty] private Rk84KeyDefinition _selectedCapsLockKey = Rk84KeyMap.Keys.First(k => k.BufferIndex == 2);
    [ObservableProperty] private bool _enableScrollLockIndicator;
    [ObservableProperty] private string _scrollLockColorHex = "#00CC6A";
    [ObservableProperty] private Rk84KeyDefinition _selectedScrollLockKey = Rk84KeyMap.Keys.First(k => k.BufferIndex == 84);
    [ObservableProperty] private bool _isCapsLockActive;
    [ObservableProperty] private bool _isScrollLockActive;

    // --- Idle Auto-Dim ---
    [ObservableProperty] private bool _idleDimEnabled;
    [ObservableProperty] private int _idleDimMinutes = 5;
    [ObservableProperty] private int _idleDimBrightnessLevel = 1;

    // --- Night Schedule ---
    [ObservableProperty] private bool _nightScheduleEnabled;
    [ObservableProperty] private int _nightStartHour = 22;
    [ObservableProperty] private int _nightEndHour = 7;
    [ObservableProperty] private int _nightBrightnessLevel = 1;
    [ObservableProperty] private SavedLightingProfile? _selectedNightProfile;

    // --- Per-App Auto-Profiles ---
    public ObservableCollection<AppProfileRule> AppRules { get; } = new();
    [ObservableProperty] private string _newRuleProcessName = string.Empty;
    [ObservableProperty] private SavedLightingProfile? _newRuleProfile;
    [ObservableProperty] private string _activeAutomationBanner = string.Empty;
    public bool HasActiveAutomationBanner => !string.IsNullOrWhiteSpace(ActiveAutomationBanner);

    // --- Global Hotkeys ---
    [ObservableProperty] private bool _globalHotkeysEnabled;

    // --- Key Blocker ---
    public ObservableCollection<BlockableKeyItemViewModel> BlockableKeys { get; } = new();
    [ObservableProperty] private bool _keyBlockerFeatureEnabled = true;
    [ObservableProperty] private bool _isKeyBlockerLocked;

    // --- Profiles ---
    public ObservableCollection<SavedLightingProfile> Profiles { get; } = new();
    [ObservableProperty] private string _newProfileName = string.Empty;
    [ObservableProperty] private string _newProfileDescription = string.Empty;

    // --- Profile Editing ---
    private SavedLightingProfile? _editingTargetProfile;
    private Dictionary<int, RgbColor> _editingPerKeyColors = new();
    [ObservableProperty] private bool _isEditingProfile;
    [ObservableProperty] private string _editProfileName = string.Empty;
    [ObservableProperty] private string _editProfileDescription = string.Empty;
    [ObservableProperty] private Rk84ModeInfo _editProfileMode = Rk84Protocol.AllModes[0];
    [ObservableProperty] private int _editProfileBrightness = 5;
    [ObservableProperty] private int _editProfileSpeed = 3;
    [ObservableProperty] private bool _editProfileRainbow;
    [ObservableProperty] private string _editProfileColorHex = "#0078D4";
    public string EditProfileBrightnessDisplay => $"{EditProfileBrightness * 20}%";

    // --- Preferences ---
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _startMinimizedToTray;
    [ObservableProperty] private bool _minimizeToTrayOnClose = true;
    [ObservableProperty] private int _backdropIndex; // 0=Mica, 1=MicaAlt, 2=Acrylic, 3=None
    [ObservableProperty] private bool _isWindowsTransparencyEnabled = true;
    [ObservableProperty] private bool _isEnergySaverActive;
    [ObservableProperty] private int _themeIndex; // 0=System, 1=Dark, 2=Light

    public AppBackdropPreference CurrentBackdropPreference => BackdropIndex switch
    {
        1 => AppBackdropPreference.MicaAlt,
        2 => AppBackdropPreference.Acrylic,
        3 => AppBackdropPreference.None,
        _ => AppBackdropPreference.Mica
    };

    public bool CanUseTransparentBackdrop => IsWindowsTransparencyEnabled && !IsEnergySaverActive;

    private string CurrentBackdropDisplayName => CurrentBackdropPreference switch
    {
        AppBackdropPreference.Mica => "Mica",
        AppBackdropPreference.MicaAlt => "Mica Alt",
        AppBackdropPreference.Acrylic => "Acrylic",
        _ => "Solid (None)"
    };

    public string BackdropStatusSubtitle => CurrentBackdropPreference == AppBackdropPreference.None
        ? "Solid surface — no transparency or blur for minimal GPU usage"
        : IsEnergySaverActive
            ? $"Windows Energy Saver is active — showing Solid until Energy Saver turns off ({CurrentBackdropDisplayName} saved)"
            : !IsWindowsTransparencyEnabled
                ? $"Windows transparency effects are disabled — showing Solid ({CurrentBackdropDisplayName} saved)"
                : CurrentBackdropPreference switch
                {
                    AppBackdropPreference.Mica => "Windows 11 Mica — subtle wallpaper tinting with minimal GPU overhead",
                    AppBackdropPreference.MicaAlt => "Windows 11 Mica Alt — deeper desktop wallpaper tinting",
                    AppBackdropPreference.Acrylic => "Windows 11 Acrylic — translucent frosted blur over windows behind the app",
                    _ => "Solid surface — no transparency or blur for minimal GPU usage"
                };

    public void SetEnergySaverState(bool isActive)
    {
        if (IsEnergySaverActive == isActive) return;
        IsEnergySaverActive = isActive;
        OnPropertyChanged(nameof(CanUseTransparentBackdrop));
        OnPropertyChanged(nameof(BackdropStatusSubtitle));
    }

    partial void OnIsWindowsTransparencyEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CanUseTransparentBackdrop));
        OnPropertyChanged(nameof(BackdropStatusSubtitle));
    }

    public string CurrentThemePreference => ThemeIndex switch { 1 => "Dark", 2 => "Light", _ => "System" };

    // --- App Updates ---
    private static readonly int[] UpdateIntervalPresets = { 1, 3, 7, 14, 30 };

    [ObservableProperty] private bool _autoCheckUpdatesEnabled = true;
    [ObservableProperty] private int _updateIntervalPresetIndex = 2; // 0=1d, 1=3d, 2=7d, 3=14d, 4=30d, 5=Custom
    [ObservableProperty] private double? _customUpdateIntervalDays = 7;

    [ObservableProperty] private string _currentAppVersion = SemVerComparer.GetCurrentAppVersion();
    [ObservableProperty] private UpdateState _updateState = UpdateState.Idle;
    [ObservableProperty] private ReleaseInfo? _availableRelease;
    [ObservableProperty] private string _updateStatusMessage = string.Empty;
    [ObservableProperty] private string _updateErrorMessage = string.Empty;
    [ObservableProperty] private DateTime? _lastUpdateCheckedUtc;
    [ObservableProperty] private double _updateDownloadProgressPercent;
    [ObservableProperty] private long _updateBytesDownloaded;
    [ObservableProperty] private long _updateTotalBytes;
    [ObservableProperty] private double _updateBytesPerSecond;
    [ObservableProperty] private UpdateInstallMode _updateInstallMode = UpdateInstallMode.Installer;
    [ObservableProperty] private bool _isUpdateBannerDismissed;

    public bool IsCustomUpdateInterval => UpdateIntervalPresetIndex == 5;
    public bool IsCheckingForUpdates => UpdateState == UpdateState.Checking;
    public bool IsUpdateDownloadActive => UpdateState is UpdateState.Downloading or UpdateState.Verifying or UpdateState.Installing;
    public bool IsUpdateProgressIndeterminate =>
        UpdateState is UpdateState.Verifying or UpdateState.Installing ||
        (UpdateState == UpdateState.Downloading && UpdateTotalBytes <= 0);
    public bool IsUpdateBusy => IsCheckingForUpdates || IsUpdateDownloadActive;
    public bool CanCheckForUpdates => !IsUpdateBusy;
    public bool CanStartUpdateDownload => HasAvailableUpdate && !IsUpdateDownloadActive && !IsCheckingForUpdates;
    public bool CanSkipUpdate => !IsUpdateDownloadActive;
    public bool CanCancelUpdateDownload => UpdateState == UpdateState.Downloading;
    public bool HasAvailableUpdate =>
        AvailableRelease is not null &&
        UpdateState is UpdateState.UpdateAvailable or UpdateState.Downloading or UpdateState.Verifying or UpdateState.Installing;
    public bool ShowUpdateBanner => HasAvailableUpdate && !IsUpdateBannerDismissed;
    public bool HasUpdateError => !string.IsNullOrWhiteSpace(UpdateErrorMessage);
    public string CurrentAppVersionTitle => $"RK84 Lighting v{CurrentAppVersion}";
    public string CheckNowButtonText => IsCheckingForUpdates ? "Checking…" : "Check now";
    public string UpdateBannerTitle => AvailableRelease is not null
        ? $"RK84 Lighting v{AvailableRelease.Version} is available"
        : string.Empty;

    public string UpdateStatusSubtitle
    {
        get
        {
            if (IsCheckingForUpdates)
                return "Checking GitHub Releases…";
            if (IsUpdateDownloadActive)
                return UpdateProgressText;
            if (HasAvailableUpdate && AvailableRelease is not null)
                return $"Update v{AvailableRelease.Version} is ready — view release notes or install automatically";
            if (UpdateState == UpdateState.Offline)
                return "You're offline — connect to the internet to check for updates";
            if (UpdateState == UpdateState.Error && !string.IsNullOrWhiteSpace(UpdateStatusMessage))
                return UpdateStatusMessage;

            var prefix = UpdateState == UpdateState.UpToDate
                ? "Up to date"
                : AutoCheckUpdatesEnabled
                    ? "Checks GitHub Releases in the background"
                    : "Automatic checks are off";
            return $"{prefix} · {FormatLastChecked(LastUpdateCheckedUtc)}";
        }
    }

    public string UpdateVersionTransitionText => AvailableRelease is not null
        ? $"v{CurrentAppVersion}  →  v{AvailableRelease.Version}"
        : $"v{CurrentAppVersion}";

    public string UpdateReleaseMetaText
    {
        get
        {
            if (AvailableRelease is null) return string.Empty;
            var parts = new List<string>(2);
            if (AvailableRelease.PublishedAtUtc is { } pub)
                parts.Add($"Released {pub.ToLocalTime():MMM d, yyyy}");
            var (_, _, sizeBytes) = AvailableRelease.SelectAsset(UpdateInstallMode);
            if (sizeBytes > 0)
            {
                var modeLabel = UpdateInstallMode == UpdateInstallMode.Portable ? "Portable" : "Installer";
                parts.Add($"{FormatBytes(sizeBytes)} ({modeLabel})");
            }
            return string.Join(" · ", parts);
        }
    }

    public string UpdateProgressText
    {
        get
        {
            var assetName = AvailableRelease?.SelectAsset(UpdateInstallMode).AssetName ?? "update";
            return UpdateState switch
            {
                UpdateState.Downloading when UpdateTotalBytes > 0 =>
                    $"Downloading {assetName}… {FormatBytes(UpdateBytesDownloaded)} / {FormatBytes(UpdateTotalBytes)} ({UpdateDownloadProgressPercent:0}%)",
                UpdateState.Downloading =>
                    $"Downloading {assetName}… {FormatBytes(UpdateBytesDownloaded)}",
                UpdateState.Verifying =>
                    "Verifying SHA-256 checksum…",
                UpdateState.Installing =>
                    "Launching updater…",
                _ => string.Empty
            };
        }
    }

    public string UpdateProgressSpeedText =>
        UpdateState == UpdateState.Downloading && UpdateBytesPerSecond > 0
            ? $"{FormatBytes((long)UpdateBytesPerSecond)}/s"
            : string.Empty;

    public event Action<string>? ThemeChangeRequested;
    public event Action<string>? NavigateRequested;
    public event Action? OpenUpdateDialogRequested;
    public event Action? UpdateSnapshotReady;

    public MainViewModel(IpcPipeClient? prewarmedIpc = null)
    {
        _dispatcher = Dispatcher.CurrentDispatcher;

        _applyDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _applyDebounceTimer.Tick += (_, _) =>
        {
            _applyDebounceTimer.Stop();
            SendManualStateCommand();
        };

        var alreadyReceivedSnap = prewarmedIpc?.LatestSnapshot;
        if (alreadyReceivedSnap is not null)
        {
            // Pre-warmed Named Pipe already delivered live state while WPF was initializing — skip redundant disk read!
            _document = alreadyReceivedSnap.Document ?? new AppStateDocument();
            _windowsSnapshot = alreadyReceivedSnap.WindowsSnapshot ?? DynamicLightingMapper.ReadCurrentSnapshot();
            InitializeLiveDeckCollection(_document.ActiveState.PerKeyColors);
            ApplyServiceSnapshot(alreadyReceivedSnap);
        }
        else
        {
            // Instant first-paint fallback from local state while Named Pipe finishes connecting (~2ms)
            _document = _store.Load();
            _windowsSnapshot = DynamicLightingMapper.ReadCurrentSnapshot();
            InitializeLiveDeckCollection(_document.ActiveState.PerKeyColors);
            ApplyDocumentToProperties(_document, updatePerKeyEditor: false);
            UpdateWindowsSnapshotSummary();
            SyncLiveDeckPreviewLocal();
        }

        _isInitializing = false;

        _ipcClient = prewarmedIpc ?? new IpcPipeClient(
            IpcConstants.PipeName,
            ensureServiceRunning: () => ProcessLauncher.EnsureServiceRunning(waitReadyMs: 1500));

        _ipcClient.SnapshotReceived += snap =>
            _dispatcher.BeginInvoke(() => ApplyServiceSnapshot(snap));

        _ipcClient.ServiceConnectionChanged += connected =>
            _dispatcher.BeginInvoke(() =>
            {
                if (!connected)
                    LastSendStatus = "Reconnecting to background service...";
            });

        if (prewarmedIpc is null)
            _ipcClient.Start();
        else if (prewarmedIpc.LatestSnapshot is not null && !ReferenceEquals(prewarmedIpc.LatestSnapshot, alreadyReceivedSnap))
            ApplyServiceSnapshot(prewarmedIpc.LatestSnapshot);
    }

    public void RequestServiceShutdown()
    {
        _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.ShutdownService });
    }

    private void InitializeLiveDeckCollection(Dictionary<int, RgbColor> savedColors)
    {
        LiveDeckKeyCaps.Clear();
        foreach (var def in Rk84KeyMap.Keys)
        {
            var col = savedColors.TryGetValue(def.BufferIndex, out var existing)
                ? existing
                : RgbColor.WindowsBlue;
            LiveDeckKeyCaps.Add(new KeyCapViewModel(def, col));
        }
    }

    /// <summary>
    /// Lazily materializes the 84 interactive Per-Key Studio ViewModels only when Per-Key Studio is opened.
    /// </summary>
    public void EnsurePerKeyEditorInitialized()
    {
        if (_perKeyCapsInitialized) return;
        _perKeyCapsInitialized = true;

        var savedColors = _document.ActiveState.PerKeyColors;
        KeyCaps.Clear();
        foreach (var def in Rk84KeyMap.Keys)
        {
            var col = savedColors.TryGetValue(def.BufferIndex, out var existing)
                ? existing
                : RgbColor.WindowsBlue;
            KeyCaps.Add(new KeyCapViewModel(def, col));
        }
    }

    private void ApplyServiceSnapshot(EngineSnapshot snap)
    {
        var prevTransparency = IsWindowsTransparencyEnabled;
        var prevTheme = CurrentThemePreference;
        var prevLightMode = WindowsSnapshot.AppsUseLightTheme;

        _suppressSend = true;
        try
        {
            _document = snap.Document ?? _document;
            ActiveDevice = snap.ActiveDevice;
            IsConnected = snap.IsConnected;
            ConnectionTitle = snap.ConnectionTitle;
            ConnectionSubtitle = snap.ConnectionSubtitle;
            LastSendStatus = snap.LastSendStatus;
            ActiveAutomationBanner = snap.ActiveAutomationBanner;
            OnPropertyChanged(nameof(HasActiveAutomationBanner));

            IsCapsLockActive = snap.IsCapsLockActive;
            IsScrollLockActive = snap.IsScrollLockActive;
            HasUnsavedPerKeyChanges = snap.HasUnsavedPerKeyChanges;

            if (snap.WindowsSnapshot is not null)
                WindowsSnapshot = snap.WindowsSnapshot;

            IsWindowsTransparencyEnabled = snap.IsWindowsTransparencyEnabled;
            if (prevTransparency != IsWindowsTransparencyEnabled)
            {
                OnPropertyChanged(nameof(CanUseTransparentBackdrop));
                OnPropertyChanged(nameof(BackdropStatusSubtitle));
            }

            // Update detected devices only if changed
            DetectedDevices.Clear();
            foreach (var d in snap.DetectedDevices)
                DetectedDevices.Add(d);

            // Update diagnostic logs cleanly
            DiagnosticLogs.Clear();
            foreach (var l in snap.DiagnosticLogs)
                DiagnosticLogs.Add(l);

            ApplyDocumentToProperties(_document, updatePerKeyEditor: !HasUnsavedPerKeyChanges);
            ApplyUpdateSnapshot(snap.UpdateStatus);
            UpdateWindowsSnapshotSummary();

            if (snap.LiveDeckColors.Count > 0)
            {
                foreach (var kc in LiveDeckKeyCaps)
                    kc.Color = snap.LiveDeckColors.TryGetValue(kc.BufferIndex, out var c) ? c : RgbColor.Black;
            }
            else
            {
                SyncLiveDeckPreviewLocal();
            }
        }
        finally
        {
            _suppressSend = false;
        }

        if (prevTransparency != IsWindowsTransparencyEnabled ||
            prevTheme != CurrentThemePreference ||
            (ThemeIndex == 0 && prevLightMode != WindowsSnapshot.AppsUseLightTheme))
        {
            ThemeChangeRequested?.Invoke(CurrentThemePreference);
        }

        UpdateSnapshotReady?.Invoke();
    }

    private void ApplyDocumentToProperties(AppStateDocument doc, bool updatePerKeyEditor)
    {
        LightingEnabled = doc.ActiveState.Enabled;
        SelectedMode = Modes.FirstOrDefault(m => m.Mode == doc.ActiveState.Mode) ?? Modes[0];
        Brightness = Math.Clamp(doc.ActiveState.Brightness, 0, 5);
        Speed = Math.Clamp(doc.ActiveState.Speed, 1, 5);
        SleepIndex = Math.Clamp(doc.ActiveState.Sleep - 1, 0, 4);
        RainbowColors = doc.ActiveState.RainbowColors;
        SetColorRgb(doc.ActiveState.SolidColor);

        if (updatePerKeyEditor && _perKeyCapsInitialized && doc.ActiveState.PerKeyColors.Count > 0)
        {
            foreach (var kc in KeyCaps)
                kc.Color = doc.ActiveState.PerKeyColors.TryGetValue(kc.BufferIndex, out var c) ? c : RgbColor.Black;
        }

        EnableWindowsSync = doc.WindowsSync.EnableWindowsSync;
        MirrorDynamicLightingSettings = doc.WindowsSync.MirrorDynamicLightingSettings;
        OnPropertyChanged(nameof(SyncModeIndex));
        TurnOffOnLock = doc.WindowsSync.TurnOffOnLock;
        LockBrightnessLevel = Math.Clamp(doc.WindowsSync.LockBrightnessLevel, 0, 2);
        TurnOffOnSleep = doc.WindowsSync.TurnOffOnSleep;

        EnableCapsLockIndicator = doc.LockIndicators.EnableCapsLockIndicator;
        CapsLockColorHex = doc.LockIndicators.CapsLockColor.ToHex();
        SelectedCapsLockKey = AllKeys.FirstOrDefault(k => k.BufferIndex == doc.LockIndicators.CapsLockKeyIndex)
                              ?? AllKeys.First(k => k.BufferIndex == 2);
        EnableScrollLockIndicator = doc.LockIndicators.EnableScrollLockIndicator;
        ScrollLockColorHex = doc.LockIndicators.ScrollLockColor.ToHex();
        SelectedScrollLockKey = AllKeys.FirstOrDefault(k => k.BufferIndex == doc.LockIndicators.ScrollLockKeyIndex)
                                ?? AllKeys.First(k => k.BufferIndex == 84);

        IdleDimEnabled = doc.IdleDim.Enabled;
        IdleDimMinutes = Math.Clamp(doc.IdleDim.IdleMinutes, 1, 60);
        IdleDimBrightnessLevel = Math.Clamp(doc.IdleDim.IdleBrightnessLevel, 0, 2);

        NightScheduleEnabled = doc.NightSchedule.Enabled;
        NightStartHour = Math.Clamp(doc.NightSchedule.StartHour, 0, 23);
        NightEndHour = Math.Clamp(doc.NightSchedule.EndHour, 0, 23);
        NightBrightnessLevel = Math.Clamp(doc.NightSchedule.NightBrightnessLevel, 0, 2);

        GlobalHotkeysEnabled = doc.Hotkeys.Enabled;

        KeyBlockerFeatureEnabled = doc.KeyBlocker.FeatureEnabled;
        IsKeyBlockerLocked = doc.KeyBlocker.FeatureEnabled && doc.KeyBlocker.IsLocked;

        var savedBlocked = new HashSet<int>(doc.KeyBlocker.BlockedVirtualKeys);
        if (BlockableKeys.Count == 0)
        {
            foreach (var opt in KeyBlockerService.SupportedKeys)
            {
                BlockableKeys.Add(new BlockableKeyItemViewModel(opt, savedBlocked.Contains(opt.VirtualKeyCode))
                {
                    SelectionChangedCallback = OnBlockedKeysSelectionChanged
                });
            }
        }
        else
        {
            foreach (var item in BlockableKeys)
                item.IsSelected = savedBlocked.Contains(item.VirtualKeyCode);
        }

        if (!_startWithWindowsChecked)
        {
            _startWithWindowsChecked = true;
            StartWithWindows = AppStateStore.IsStartWithWindowsEnabled();
        }
        StartMinimizedToTray = doc.Preferences.StartMinimizedToTray;
        MinimizeToTrayOnClose = doc.Preferences.MinimizeToTrayOnClose;
        BackdropIndex = doc.Preferences.GetEffectiveBackdropPreference() switch
        {
            AppBackdropPreference.MicaAlt => 1,
            AppBackdropPreference.Acrylic => 2,
            AppBackdropPreference.None => 3,
            _ => 0
        };
        IsWindowsTransparencyEnabled = WindowsSnapshot.TransparencyEnabled;
        ThemeIndex = doc.Preferences.Theme switch { "Dark" => 1, "Light" => 2, _ => 0 };

        AutoCheckUpdatesEnabled = doc.Updates.AutoCheckEnabled;
        ApplyUpdateIntervalDaysToUi(doc.Updates.GetClampedIntervalDays());
        LastUpdateCheckedUtc = doc.Updates.LastCheckedUtc;
        RaiseUpdateDerivedProperties();

        // Preserve editor target while user is actively editing a profile
        if (!IsEditingProfile)
        {
            var prevNightId = doc.NightSchedule.NightProfileId;
            var prevNewRuleId = NewRuleProfile?.Id;

            if (!ProfilesMatch(Profiles, doc.Profiles))
            {
                Profiles.Clear();
                foreach (var p in doc.Profiles)
                    Profiles.Add(p);
            }

            SelectedNightProfile = Profiles.FirstOrDefault(p => p.Id == prevNightId);
            NewRuleProfile = Profiles.FirstOrDefault(p => p.Id == prevNewRuleId) ?? Profiles.FirstOrDefault();
        }

        if (!AppRulesMatch(AppRules, doc.AppRules))
        {
            AppRules.Clear();
            foreach (var r in doc.AppRules)
                AppRules.Add(r);
        }
    }

    private void SetColorRgb(RgbColor color)
    {
        var prev = _suppressSend;
        _suppressSend = true;
        try
        {
            Red = color.R;
            Green = color.G;
            Blue = color.B;
            HexColor = color.ToHex();
            OnPropertyChanged(nameof(CurrentSolidColor));
        }
        finally
        {
            _suppressSend = prev;
        }
    }

    private void SetBrushRgb(RgbColor color)
    {
        BrushRed = color.R;
        BrushGreen = color.G;
        BrushBlue = color.B;
        BrushHex = color.ToHex();
        OnPropertyChanged(nameof(CurrentBrushColor));
    }

    private void UpdateWindowsSnapshotSummary()
    {
        WindowsAccentHex = WindowsSnapshot.SystemAccentColor.ToHex();
        if (MirrorDynamicLightingSettings)
        {
            var status = WindowsSnapshot.AmbientLightingEnabled ? "On" : "Off";
            WindowsSyncSummary =
                $"{status} · {WindowsSnapshot.EffectType} · {WindowsSnapshot.EffectiveColor.ToHex()} · {WindowsSnapshot.BrightnessPercent}%";
        }
        else
        {
            WindowsSyncSummary = $"System accent {WindowsSnapshot.SystemAccentColor.ToHex()} · Steady";
        }
    }

    private void SyncLiveDeckPreviewLocal()
    {
        if (LiveDeckKeyCaps.Count == 0) return;

        var scale = LightingEnabled ? Math.Clamp(Brightness / 5.0, 0.18, 1.0) : 0.0;
        var capsColor = RgbColor.FromHex(CapsLockColorHex, new RgbColor(255, 185, 0));
        var scrollColor = RgbColor.FromHex(ScrollLockColorHex, new RgbColor(0, 204, 106));

        for (var i = 0; i < LiveDeckKeyCaps.Count; i++)
        {
            var kc = LiveDeckKeyCaps[i];
            RgbColor col;
            if (!LightingEnabled)
                col = RgbColor.Black;
            else if (SelectedMode.Mode == Rk84LightMode.Custom)
            {
                if (_perKeyCapsInitialized && i < KeyCaps.Count)
                    col = KeyCaps[i].Color;
                else
                    col = _document.ActiveState.PerKeyColors.TryGetValue(kc.BufferIndex, out var saved) ? saved : RgbColor.Black;
            }
            else if (RainbowColors)
                col = HsvToRgb((kc.X / Rk84KeyMap.TotalUnitsWidth) * 300.0, 0.85, 1.0);
            else
                col = CurrentSolidColor;

            if (scale < 0.999) col = col.Scale(scale);
            if (EnableCapsLockIndicator && IsCapsLockActive && SelectedCapsLockKey?.BufferIndex == kc.BufferIndex)
                col = capsColor;
            if (EnableScrollLockIndicator && IsScrollLockActive && SelectedScrollLockKey?.BufferIndex == kc.BufferIndex)
                col = scrollColor;

            kc.Color = col;
        }
    }

    // --- Navigation ---

    [RelayCommand]
    private void NavigateTo(string section) => NavigateRequested?.Invoke(section);

    // --- Device & Quick Actions ---

    [RelayCommand]
    public void RefreshDevices()
        => _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.RefreshDevices });

    [RelayCommand]
    public void ToggleLighting()
        => _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.ToggleLighting });

    [RelayCommand]
    public void ToggleWindowsSync()
        => _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.ToggleWindowsSync });

    [RelayCommand]
    public void SetQuickBrightness(string levelStr)
    {
        if (int.TryParse(levelStr, out var level))
            _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.SetQuickBrightness, IntValue = Math.Clamp(level, 0, 5) });
    }

    [RelayCommand]
    public void ToggleKeyBlockerLock()
    {
        if (!KeyBlockerFeatureEnabled) return;
        _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.ToggleKeyBlocker });
    }

    // --- Lighting Property Hooks ---

    partial void OnLightingEnabledChanged(bool value)
    {
        SyncLiveDeckPreviewLocal();
        if (_isInitializing || _suppressSend) return;
        DisableWindowsSyncLocally();
        ScheduleManualApply();
    }

    partial void OnSelectedModeChanged(Rk84ModeInfo value)
    {
        OnPropertyChanged(nameof(ShowColorControls));
        OnPropertyChanged(nameof(ShowSpeedControls));
        OnPropertyChanged(nameof(ShowRainbowToggle));
        SyncLiveDeckPreviewLocal();
        if (_isInitializing || _suppressSend) return;
        DisableWindowsSyncLocally();
        ScheduleManualApply();
    }

    partial void OnBrightnessChanged(int value)
    {
        OnPropertyChanged(nameof(BrightnessDisplay));
        SyncLiveDeckPreviewLocal();
        if (_isInitializing || _suppressSend) return;
        DisableWindowsSyncLocally();
        ScheduleManualApply();
    }

    partial void OnSpeedChanged(int value)
    {
        if (_isInitializing || _suppressSend) return;
        DisableWindowsSyncLocally();
        ScheduleManualApply();
    }

    partial void OnSleepIndexChanged(int value)
    {
        if (_isInitializing || _suppressSend) return;
        ScheduleManualApply();
    }

    partial void OnRainbowColorsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowColorControls));
        SyncLiveDeckPreviewLocal();
        if (_isInitializing || _suppressSend) return;
        DisableWindowsSyncLocally();
        ScheduleManualApply();
    }

    partial void OnRedChanged(int value) => OnRgbSliderChanged();
    partial void OnGreenChanged(int value) => OnRgbSliderChanged();
    partial void OnBlueChanged(int value) => OnRgbSliderChanged();

    private void OnRgbSliderChanged()
    {
        if (_isInitializing || _suppressSend) return;
        HexColor = CurrentSolidColor.ToHex();
        OnPropertyChanged(nameof(CurrentSolidColor));
        SyncLiveDeckPreviewLocal();
        DisableWindowsSyncLocally();
        ScheduleManualApply();
    }

    private void DisableWindowsSyncLocally()
    {
        if (!EnableWindowsSync) return;
        var prev = _suppressSend;
        _suppressSend = true;
        EnableWindowsSync = false;
        _suppressSend = prev;
    }

    [RelayCommand]
    private void SelectSwatch(string hex)
    {
        var rgb = RgbColor.FromHex(hex);
        _suppressSend = true;
        SetColorRgb(rgb);
        RainbowColors = false;
        EnableWindowsSync = false;
        _suppressSend = false;
        SyncLiveDeckPreviewLocal();
        ScheduleManualApply();
    }

    [RelayCommand]
    private void ApplyHexColor(string? hexInput)
    {
        if (string.IsNullOrWhiteSpace(hexInput)) return;
        var rgb = RgbColor.FromHex(hexInput, CurrentSolidColor);
        _suppressSend = true;
        SetColorRgb(rgb);
        RainbowColors = false;
        EnableWindowsSync = false;
        _suppressSend = false;
        SyncLiveDeckPreviewLocal();
        ScheduleManualApply();
    }

    [RelayCommand]
    private void UseWindowsAccentForManual()
    {
        var accent = DynamicLightingMapper.ReadSystemAccentColor();
        _suppressSend = true;
        SetColorRgb(accent);
        RainbowColors = false;
        EnableWindowsSync = false;
        _suppressSend = false;
        SyncLiveDeckPreviewLocal();
        ScheduleManualApply();
    }

    private void ScheduleManualApply()
    {
        _applyDebounceTimer.Stop();
        _applyDebounceTimer.Start();
    }

    private void SendManualStateCommand()
    {
        _ipcClient.SendCommand(new IpcCommand
        {
            Type = IpcCommandType.ApplyManualState,
            LightingState = BuildCurrentStateFromUi()
        });
    }

    // --- Per-Key Studio ---

    partial void OnBrushRedChanged(int value) => SyncBrushHex();
    partial void OnBrushGreenChanged(int value) => SyncBrushHex();
    partial void OnBrushBlueChanged(int value) => SyncBrushHex();

    private void SyncBrushHex()
    {
        BrushHex = CurrentBrushColor.ToHex();
        OnPropertyChanged(nameof(CurrentBrushColor));
    }

    partial void OnActiveToolChanged(PerKeyTool value)
    {
        OnPropertyChanged(nameof(IsPaintTool));
        OnPropertyChanged(nameof(IsEraseTool));
        OnPropertyChanged(nameof(IsEyedropperTool));
    }

    [RelayCommand]
    private void SelectBrushSwatch(string hex) => SetBrushRgb(RgbColor.FromHex(hex));

    [RelayCommand]
    private void UseWindowsAccentForBrush() => SetBrushRgb(DynamicLightingMapper.ReadSystemAccentColor());

    [RelayCommand]
    private void SetTool(string toolName)
    {
        if (Enum.TryParse<PerKeyTool>(toolName, ignoreCase: true, out var tool))
            ActiveTool = tool;
    }

    public void InteractWithKey(KeyCapViewModel key)
    {
        switch (ActiveTool)
        {
            case PerKeyTool.Paint:
                key.Color = CurrentBrushColor;
                HasUnsavedPerKeyChanges = true;
                break;
            case PerKeyTool.Erase:
                key.Color = RgbColor.Black;
                HasUnsavedPerKeyChanges = true;
                break;
            case PerKeyTool.Eyedropper:
                SetBrushRgb(key.Color);
                ActiveTool = PerKeyTool.Paint;
                return;
        }

        if (SelectedMode.Mode == Rk84LightMode.Custom)
            SyncLiveDeckPreviewLocal();

        if (LivePreviewPerKey && IsConnected)
            SendPerKeyPreviewCommand();
    }

    [RelayCommand]
    private void FillPerKeyZone(string zone)
    {
        EnsurePerKeyEditorInitialized();
        var targetIndices = zone switch
        {
            "All" => Rk84KeyMap.Keys.Select(k => k.BufferIndex).ToHashSet(),
            "WASD" => Rk84KeyMap.WasdIndices,
            "Arrows" => Rk84KeyMap.ArrowIndices,
            "Clear" => Rk84KeyMap.Keys.Select(k => k.BufferIndex).ToHashSet(),
            _ => Rk84KeyMap.GetIndicesByZone(zone).ToHashSet()
        };

        var fillColor = zone == "Clear" ? RgbColor.Black : CurrentBrushColor;
        foreach (var kc in KeyCaps)
        {
            if (targetIndices.Contains(kc.BufferIndex))
                kc.Color = fillColor;
        }

        HasUnsavedPerKeyChanges = true;
        if (SelectedMode.Mode == Rk84LightMode.Custom)
            SyncLiveDeckPreviewLocal();

        if (LivePreviewPerKey && IsConnected)
            SendPerKeyPreviewCommand();
    }

    private void SendPerKeyPreviewCommand()
    {
        _ipcClient.SendCommand(new IpcCommand
        {
            Type = IpcCommandType.SendPerKeyPreview,
            PerKeyColors = KeyCaps.ToDictionary(k => k.BufferIndex, k => k.Color),
            IntValue = Brightness
        });
    }

    [RelayCommand]
    private void SavePerKeyToKeyboard()
    {
        EnsurePerKeyEditorInitialized();
        _suppressSend = true;
        EnableWindowsSync = false;
        SelectedMode = Modes.First(m => m.Mode == Rk84LightMode.Custom);
        LightingEnabled = true;
        _suppressSend = false;

        HasUnsavedPerKeyChanges = false;
        SyncLiveDeckPreviewLocal();

        _ipcClient.SendCommand(new IpcCommand
        {
            Type = IpcCommandType.SavePerKeyToKeyboard,
            LightingState = BuildCurrentStateFromUi()
        });
    }

    // --- Windows Sync / Lock Indicators / Automations / Preferences Hooks ---

    partial void OnEnableWindowsSyncChanged(bool value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnMirrorDynamicLightingSettingsChanged(bool value)
    {
        OnPropertyChanged(nameof(SyncModeIndex));
        UpdateWindowsSnapshotSummary();
        if (!_isInitializing && !_suppressSend) PushConfigUpdate();
    }
    partial void OnTurnOffOnLockChanged(bool value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnLockBrightnessLevelChanged(int value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnTurnOffOnSleepChanged(bool value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }

    partial void OnEnableCapsLockIndicatorChanged(bool value) { SyncLiveDeckPreviewLocal(); if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnCapsLockColorHexChanged(string value) { if (IsValidHexColor(value)) { SyncLiveDeckPreviewLocal(); if (!_isInitializing && !_suppressSend) PushConfigUpdate(); } }
    partial void OnSelectedCapsLockKeyChanged(Rk84KeyDefinition value) { SyncLiveDeckPreviewLocal(); if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnEnableScrollLockIndicatorChanged(bool value) { SyncLiveDeckPreviewLocal(); if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnScrollLockColorHexChanged(string value) { if (IsValidHexColor(value)) { SyncLiveDeckPreviewLocal(); if (!_isInitializing && !_suppressSend) PushConfigUpdate(); } }
    partial void OnSelectedScrollLockKeyChanged(Rk84KeyDefinition value) { SyncLiveDeckPreviewLocal(); if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }

    partial void OnIdleDimEnabledChanged(bool value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnIdleDimMinutesChanged(int value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnIdleDimBrightnessLevelChanged(int value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }

    partial void OnNightScheduleEnabledChanged(bool value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnNightStartHourChanged(int value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnNightEndHourChanged(int value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnNightBrightnessLevelChanged(int value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }
    partial void OnSelectedNightProfileChanged(SavedLightingProfile? value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }

    partial void OnGlobalHotkeysEnabledChanged(bool value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }

    partial void OnKeyBlockerFeatureEnabledChanged(bool value)
    {
        if (_isInitializing || _suppressSend) return;
        if (!value && IsKeyBlockerLocked)
            IsKeyBlockerLocked = false;
        PushConfigUpdate();
    }

    partial void OnIsKeyBlockerLockedChanged(bool value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }

    private void OnBlockedKeysSelectionChanged()
    {
        if (!_isInitializing && !_suppressSend) PushConfigUpdate();
    }

    [RelayCommand]
    private void SelectCapsColorSwatch(string hex) => CapsLockColorHex = hex;

    [RelayCommand]
    private void SelectScrollColorSwatch(string hex) => ScrollLockColorHex = hex;

    [RelayCommand]
    private void SyncWithWindowsNow()
        => _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.SyncWithWindowsNow });

    [RelayCommand]
    private void SwitchToManualMode()
        => _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.SwitchToManualMode });

    [RelayCommand]
    private void OpenWindowsDynamicLightingSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:personalization-lighting") { UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private void AddAppRule()
    {
        var proc = NewRuleProcessName.Trim();
        if (proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            proc = proc[..^4];
        if (string.IsNullOrWhiteSpace(proc) || NewRuleProfile is null)
            return;

        AppRules.Add(new AppProfileRule
        {
            ProcessName = proc,
            ProfileId = NewRuleProfile.Id,
            Enabled = true
        });
        NewRuleProcessName = string.Empty;
        PushConfigUpdate();
    }

    [RelayCommand]
    private void DeleteAppRule(AppProfileRule? rule)
    {
        if (rule is null) return;
        AppRules.Remove(rule);
        PushConfigUpdate();
    }

    public string GetProfileNameById(string? id)
        => Profiles.FirstOrDefault(p => p.Id == id)?.Name ?? "Dim current lighting";

    // --- Profiles ---

    [RelayCommand]
    private void SaveCurrentAsProfile()
    {
        var name = string.IsNullOrWhiteSpace(NewProfileName)
            ? $"{SelectedMode.Name} ({DateTime.Now:HH:mm})"
            : NewProfileName.Trim();

        var profile = new SavedLightingProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            Description = string.IsNullOrWhiteSpace(NewProfileDescription)
                ? $"{SelectedMode.Name} · {CurrentSolidColor.ToHex()} · {Brightness * 20}%"
                : NewProfileDescription.Trim(),
            State = BuildCurrentStateFromUi()
        };

        Profiles.Insert(0, profile);
        NewProfileName = string.Empty;
        NewProfileDescription = string.Empty;
        PushConfigUpdate();
    }

    [RelayCommand]
    private void ApplyProfile(SavedLightingProfile? profile)
    {
        if (profile is null) return;
        _ipcClient.SendCommand(new IpcCommand
        {
            Type = IpcCommandType.ApplyProfile,
            StringValue = profile.Id
        });
    }

    [RelayCommand]
    private void DeleteProfile(SavedLightingProfile? profile)
    {
        if (profile is null) return;
        if (ReferenceEquals(_editingTargetProfile, profile))
            CancelEditProfile();
        Profiles.Remove(profile);
        PushConfigUpdate();
    }

    partial void OnEditProfileBrightnessChanged(int value)
        => OnPropertyChanged(nameof(EditProfileBrightnessDisplay));

    [RelayCommand]
    private void BeginEditProfile(SavedLightingProfile? profile)
    {
        if (profile is null) return;
        _editingTargetProfile = profile;
        EditProfileName = profile.Name;
        EditProfileDescription = profile.Description;
        EditProfileMode = Modes.FirstOrDefault(m => m.Mode == profile.State.Mode) ?? Modes[0];
        EditProfileBrightness = Math.Clamp(profile.State.Brightness, 0, 5);
        EditProfileSpeed = Math.Clamp(profile.State.Speed, 1, 5);
        EditProfileRainbow = profile.State.RainbowColors;
        EditProfileColorHex = profile.State.SolidColor.ToHex();
        _editingPerKeyColors = new Dictionary<int, RgbColor>(profile.State.PerKeyColors);
        IsEditingProfile = true;
    }

    [RelayCommand]
    private void SelectEditProfileSwatch(string hex) => EditProfileColorHex = hex;

    [RelayCommand]
    private void CaptureCurrentIntoEditedProfile()
    {
        if (_editingTargetProfile is null) return;
        var current = BuildCurrentStateFromUi();
        EditProfileMode = Modes.FirstOrDefault(m => m.Mode == current.Mode) ?? Modes[0];
        EditProfileBrightness = Math.Clamp(current.Brightness, 0, 5);
        EditProfileSpeed = Math.Clamp(current.Speed, 1, 5);
        EditProfileRainbow = current.RainbowColors;
        EditProfileColorHex = current.SolidColor.ToHex();
        _editingPerKeyColors = new Dictionary<int, RgbColor>(current.PerKeyColors);
        LastSendStatus = "Captured live lighting into profile editor";
    }

    [RelayCommand]
    private void SaveEditedProfile()
    {
        if (_editingTargetProfile is null) return;

        var idx = Profiles.IndexOf(_editingTargetProfile);
        if (idx < 0)
        {
            CancelEditProfile();
            return;
        }

        var updated = new SavedLightingProfile
        {
            Id = _editingTargetProfile.Id,
            Name = string.IsNullOrWhiteSpace(EditProfileName) ? _editingTargetProfile.Name : EditProfileName.Trim(),
            Description = EditProfileDescription.Trim(),
            State = new Rk84LightingState
            {
                Enabled = EditProfileBrightness > 0,
                Mode = EditProfileMode.Mode,
                Brightness = Math.Clamp(EditProfileBrightness, 0, 5),
                Speed = Math.Clamp(EditProfileSpeed, 1, 5),
                Sleep = _editingTargetProfile.State.Sleep,
                RainbowColors = EditProfileRainbow,
                SolidColor = RgbColor.FromHex(EditProfileColorHex, _editingTargetProfile.State.SolidColor),
                PerKeyColors = new Dictionary<int, RgbColor>(_editingPerKeyColors)
            }
        };

        var wasNightSelected = SelectedNightProfile?.Id == updated.Id;
        var wasNewRuleSelected = NewRuleProfile?.Id == updated.Id;

        Profiles[idx] = updated;
        if (wasNightSelected) SelectedNightProfile = updated;
        if (wasNewRuleSelected) NewRuleProfile = updated;

        CancelEditProfile();
        LastSendStatus = $"Updated profile '{updated.Name}'";
        PushConfigUpdate();
    }

    [RelayCommand]
    private void CancelEditProfile()
    {
        _editingTargetProfile = null;
        _editingPerKeyColors.Clear();
        IsEditingProfile = false;
    }

    [RelayCommand]
    private void ExportProfile(SavedLightingProfile? profile)
    {
        if (profile is null) return;
        var safeName = string.Concat(profile.Name.Split(Path.GetInvalidFileNameChars()));
        var dialog = new SaveFileDialog
        {
            Title = "Export RK84 Profile",
            Filter = "RK84 Lighting Profile (*.json)|*.json",
            FileName = string.IsNullOrWhiteSpace(safeName) ? "rk84-profile.json" : $"{safeName}.json"
        };

        if (dialog.ShowDialog() == true)
        {
            AppStateStore.ExportProfileToFile(profile, dialog.FileName);
            LastSendStatus = $"Exported '{profile.Name}'";
        }
    }

    [RelayCommand]
    private void ImportProfile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import RK84 Profile",
            Filter = "RK84 Lighting Profile (*.json)|*.json"
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                var imported = AppStateStore.ImportProfileFromFile(dialog.FileName);
                if (imported is not null)
                {
                    Profiles.Insert(0, imported);
                    LastSendStatus = $"Imported '{imported.Name}'";
                    PushConfigUpdate();
                }
            }
            catch
            {
                LastSendStatus = "Invalid profile file";
            }
        }
    }

    // --- Preferences ---

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_isInitializing || _suppressSend) return;
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exe))
            AppStateStore.SetStartWithWindows(value, exe, StartMinimizedToTray);
        PushConfigUpdate();
    }

    partial void OnStartMinimizedToTrayChanged(bool value)
    {
        if (_isInitializing || _suppressSend) return;
        if (StartWithWindows)
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
                AppStateStore.SetStartWithWindows(true, exe, value);
        }
        PushConfigUpdate();
    }

    partial void OnMinimizeToTrayOnCloseChanged(bool value) { if (!_isInitializing && !_suppressSend) PushConfigUpdate(); }

    partial void OnBackdropIndexChanged(int value)
    {
        OnPropertyChanged(nameof(CurrentBackdropPreference));
        OnPropertyChanged(nameof(BackdropStatusSubtitle));
        if (_isInitializing || _suppressSend) return;
        ThemeChangeRequested?.Invoke(CurrentThemePreference);
        PushConfigUpdate();
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (_isInitializing || _suppressSend) return;
        ThemeChangeRequested?.Invoke(CurrentThemePreference);
        PushConfigUpdate();
    }

    // --- App Updates ---

    partial void OnAutoCheckUpdatesEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(UpdateStatusSubtitle));
        if (_isInitializing || _suppressSend) return;
        PushConfigUpdate();
    }

    partial void OnUpdateIntervalPresetIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsCustomUpdateInterval));
        if (_isInitializing || _suppressSend) return;
        if (value >= 0 && value < UpdateIntervalPresets.Length)
        {
            _suppressSend = true;
            try { CustomUpdateIntervalDays = UpdateIntervalPresets[value]; }
            finally { _suppressSend = false; }
        }
        PushConfigUpdate();
    }

    partial void OnCustomUpdateIntervalDaysChanged(double? value)
    {
        if (_isInitializing || _suppressSend) return;
        if (value is null) return;

        var clamped = Math.Clamp((int)Math.Round(value.Value), UpdateOptions.MinIntervalDays, UpdateOptions.MaxIntervalDays);
        if (Math.Abs(value.Value - clamped) > 0.001)
        {
            _suppressSend = true;
            try { CustomUpdateIntervalDays = clamped; }
            finally { _suppressSend = false; }
        }

        PushConfigUpdate();
    }

    private int GetEffectiveUpdateIntervalDays()
    {
        if (UpdateIntervalPresetIndex >= 0 && UpdateIntervalPresetIndex < UpdateIntervalPresets.Length)
            return UpdateIntervalPresets[UpdateIntervalPresetIndex];

        return Math.Clamp(
            (int)Math.Round(CustomUpdateIntervalDays ?? UpdateOptions.DefaultIntervalDays),
            UpdateOptions.MinIntervalDays,
            UpdateOptions.MaxIntervalDays);
    }

    private void ApplyUpdateIntervalDaysToUi(int days)
    {
        days = Math.Clamp(days, UpdateOptions.MinIntervalDays, UpdateOptions.MaxIntervalDays);
        var presetIdx = Array.IndexOf(UpdateIntervalPresets, days);
        if (presetIdx >= 0 && UpdateIntervalPresetIndex != 5)
        {
            UpdateIntervalPresetIndex = presetIdx;
            CustomUpdateIntervalDays = days;
        }
        else if (presetIdx < 0)
        {
            UpdateIntervalPresetIndex = 5;
            CustomUpdateIntervalDays = days;
        }
        else
        {
            CustomUpdateIntervalDays = days;
        }
        OnPropertyChanged(nameof(IsCustomUpdateInterval));
    }

    private void ApplyUpdateSnapshot(UpdateStatusSnapshot? snap)
    {
        if (snap is null) return;

        if (!string.IsNullOrWhiteSpace(snap.CurrentVersion))
            CurrentAppVersion = snap.CurrentVersion;
        UpdateState = snap.State;
        AvailableRelease = snap.AvailableRelease;
        UpdateStatusMessage = snap.StatusMessage ?? string.Empty;
        UpdateErrorMessage = snap.ErrorMessage ?? string.Empty;
        LastUpdateCheckedUtc = snap.LastCheckedUtc ?? _document.Updates.LastCheckedUtc;
        UpdateDownloadProgressPercent = snap.DownloadProgressPercent;
        UpdateBytesDownloaded = snap.BytesDownloaded;
        UpdateTotalBytes = snap.TotalBytes;
        UpdateBytesPerSecond = snap.BytesPerSecond;
        UpdateInstallMode = snap.InstallMode;
        IsUpdateBannerDismissed = snap.IsBannerDismissed;

        RaiseUpdateDerivedProperties();
    }

    private void RaiseUpdateDerivedProperties()
    {
        OnPropertyChanged(nameof(IsCheckingForUpdates));
        OnPropertyChanged(nameof(IsUpdateDownloadActive));
        OnPropertyChanged(nameof(IsUpdateProgressIndeterminate));
        OnPropertyChanged(nameof(IsUpdateBusy));
        OnPropertyChanged(nameof(CanCheckForUpdates));
        OnPropertyChanged(nameof(CanStartUpdateDownload));
        OnPropertyChanged(nameof(CanSkipUpdate));
        OnPropertyChanged(nameof(CanCancelUpdateDownload));
        OnPropertyChanged(nameof(HasAvailableUpdate));
        OnPropertyChanged(nameof(ShowUpdateBanner));
        OnPropertyChanged(nameof(HasUpdateError));
        OnPropertyChanged(nameof(CurrentAppVersionTitle));
        OnPropertyChanged(nameof(CheckNowButtonText));
        OnPropertyChanged(nameof(UpdateBannerTitle));
        OnPropertyChanged(nameof(UpdateStatusSubtitle));
        OnPropertyChanged(nameof(UpdateVersionTransitionText));
        OnPropertyChanged(nameof(UpdateReleaseMetaText));
        OnPropertyChanged(nameof(UpdateProgressText));
        OnPropertyChanged(nameof(UpdateProgressSpeedText));
    }

    [RelayCommand]
    private void CheckForUpdates()
    {
        if (!CanCheckForUpdates) return;
        _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.CheckForUpdatesNow });
    }

    [RelayCommand]
    private void OpenUpdateDialog()
    {
        if (!HasAvailableUpdate) return;
        OpenUpdateDialogRequested?.Invoke();
    }

    [RelayCommand]
    private void OpenUpdateAndDownload()
    {
        if (!HasAvailableUpdate) return;
        OpenUpdateDialogRequested?.Invoke();
        if (CanStartUpdateDownload)
            _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.DownloadAndInstallUpdate });
    }

    [RelayCommand]
    private void DownloadAndInstallUpdate()
    {
        if (!CanStartUpdateDownload) return;
        _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.DownloadAndInstallUpdate });
    }

    [RelayCommand]
    private void CancelUpdateDownload()
    {
        if (!CanCancelUpdateDownload) return;
        _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.CancelUpdateDownload });
    }

    [RelayCommand]
    private void SkipUpdateVersion()
    {
        if (!HasAvailableUpdate || IsUpdateDownloadActive) return;
        _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.SkipUpdateVersion });
    }

    [RelayCommand]
    private void DismissUpdateBanner()
    {
        IsUpdateBannerDismissed = true;
        OnPropertyChanged(nameof(ShowUpdateBanner));
        _ipcClient.SendCommand(new IpcCommand { Type = IpcCommandType.DismissUpdateBanner });
    }

    [RelayCommand]
    private void OpenReleaseOnGitHub()
    {
        var url = AvailableRelease?.HtmlUrl;
        if (string.IsNullOrWhiteSpace(url))
            url = GitHubUpdateService.ReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private static string FormatLastChecked(DateTime? utc)
    {
        if (utc is null) return "Never checked";
        var local = utc.Value.ToLocalTime();
        var diff = DateTime.Now - local;
        if (diff.TotalMinutes < 1) return "Last checked just now";
        if (diff.TotalHours < 1) return $"Last checked {(int)diff.TotalMinutes}m ago";
        if (local.Date == DateTime.Today) return $"Last checked today at {local:h:mm tt}";
        if (local.Date == DateTime.Today.AddDays(-1)) return $"Last checked yesterday at {local:h:mm tt}";
        return $"Last checked {local:MMM d, yyyy}";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        var kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        var mb = kb / 1024.0;
        return $"{mb:0.##} MB";
    }

    private Rk84LightingState BuildCurrentStateFromUi() => new()
    {
        Enabled = LightingEnabled,
        Mode = SelectedMode.Mode,
        Brightness = Brightness,
        Speed = Speed,
        Sleep = SleepIndex + 1,
        RainbowColors = RainbowColors,
        SolidColor = CurrentSolidColor,
        PerKeyColors = _perKeyCapsInitialized
            ? KeyCaps.ToDictionary(k => k.BufferIndex, k => k.Color)
            : new Dictionary<int, RgbColor>(_document.ActiveState.PerKeyColors)
    };

    private static bool ProfilesMatch(ObservableCollection<SavedLightingProfile> current, List<SavedLightingProfile> incoming)
    {
        if (current.Count != incoming.Count) return false;
        for (var i = 0; i < current.Count; i++)
        {
            var a = current[i];
            var b = incoming[i];
            if (a.Id != b.Id || a.Name != b.Name || a.Description != b.Description ||
                a.State.Mode != b.State.Mode || a.State.Brightness != b.State.Brightness ||
                a.State.SolidColor != b.State.SolidColor || a.State.RainbowColors != b.State.RainbowColors)
                return false;
        }
        return true;
    }

    private static bool AppRulesMatch(ObservableCollection<AppProfileRule> current, List<AppProfileRule> incoming)
    {
        if (current.Count != incoming.Count) return false;
        for (var i = 0; i < current.Count; i++)
        {
            var a = current[i];
            var b = incoming[i];
            if (a.Id != b.Id || a.ProcessName != b.ProcessName || a.ProfileId != b.ProfileId || a.Enabled != b.Enabled)
                return false;
        }
        return true;
    }

    private void PushConfigUpdate()
    {
        _document.WindowsSync.EnableWindowsSync = EnableWindowsSync;
        _document.WindowsSync.MirrorDynamicLightingSettings = MirrorDynamicLightingSettings;
        _document.WindowsSync.TurnOffOnLock = TurnOffOnLock;
        _document.WindowsSync.LockBrightnessLevel = LockBrightnessLevel;
        _document.WindowsSync.TurnOffOnSleep = TurnOffOnSleep;
        _document.WindowsSync.UseFlashSafeTransientSync = true;

        _document.LockIndicators.EnableCapsLockIndicator = EnableCapsLockIndicator;
        _document.LockIndicators.CapsLockColor = RgbColor.FromHex(CapsLockColorHex, new RgbColor(255, 185, 0));
        _document.LockIndicators.CapsLockKeyIndex = SelectedCapsLockKey?.BufferIndex ?? 2;
        _document.LockIndicators.EnableScrollLockIndicator = EnableScrollLockIndicator;
        _document.LockIndicators.ScrollLockColor = RgbColor.FromHex(ScrollLockColorHex, new RgbColor(0, 204, 106));
        _document.LockIndicators.ScrollLockKeyIndex = SelectedScrollLockKey?.BufferIndex ?? 84;

        _document.IdleDim.Enabled = IdleDimEnabled;
        _document.IdleDim.IdleMinutes = IdleDimMinutes;
        _document.IdleDim.IdleBrightnessLevel = IdleDimBrightnessLevel;

        _document.NightSchedule.Enabled = NightScheduleEnabled;
        _document.NightSchedule.StartHour = NightStartHour;
        _document.NightSchedule.EndHour = NightEndHour;
        _document.NightSchedule.NightBrightnessLevel = NightBrightnessLevel;
        _document.NightSchedule.NightProfileId = SelectedNightProfile?.Id;

        _document.AppRules = AppRules.ToList();
        _document.Hotkeys.Enabled = GlobalHotkeysEnabled;

        _document.KeyBlocker.FeatureEnabled = KeyBlockerFeatureEnabled;
        _document.KeyBlocker.IsLocked = IsKeyBlockerLocked;
        _document.KeyBlocker.BlockedVirtualKeys = BlockableKeys
            .Where(k => k.IsSelected)
            .Select(k => k.VirtualKeyCode)
            .ToList();

        _document.Preferences.StartWithWindows = StartWithWindows;
        _document.Preferences.StartMinimizedToTray = StartMinimizedToTray;
        _document.Preferences.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
        _document.Preferences.SetBackdropPreference(CurrentBackdropPreference);
        _document.Preferences.Theme = CurrentThemePreference;
        _document.Updates.AutoCheckEnabled = AutoCheckUpdatesEnabled;
        _document.Updates.CheckIntervalDays = GetEffectiveUpdateIntervalDays();
        _document.Profiles = Profiles.ToList();

        _ipcClient.SendCommand(new IpcCommand
        {
            Type = IpcCommandType.UpdateDocumentConfig,
            Document = _document
        });
    }

    private static bool IsValidHexColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var span = hex.AsSpan().Trim();
        if (span.StartsWith("#")) span = span[1..];
        if (span.Length != 6) return false;
        foreach (var ch in span)
        {
            var ok = (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
            if (!ok) return false;
        }
        return true;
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
        _applyDebounceTimer.Stop();
        _ipcClient.Dispose();
    }
}
