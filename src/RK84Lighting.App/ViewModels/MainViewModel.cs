using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using RK84Lighting.Core.Automation;
using RK84Lighting.Core.Hid;
using RK84Lighting.Core.Layout;
using RK84Lighting.Core.Models;
using RK84Lighting.Core.Storage;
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

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly Rk84HidService _hidService = new();
    private readonly AppStateStore _store = new();
    private readonly WindowsSyncWatcher _windowsWatcher = new();
    private readonly KeyBlockerService _keyBlocker = new();
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _applyDebounceTimer;
    private readonly DispatcherTimer _transientHeartbeatTimer;
    private readonly DispatcherTimer _lockKeyTimer;
    private readonly DispatcherTimer _automationTimer;

    private AppStateDocument _document;
    private bool _isInitializing = true;
    private bool _suppressAutoApply;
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
    private bool _isWindowVisible = true;

    // --- Device State ---
    [ObservableProperty] private Rk84DeviceInfo? _activeDevice;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private string _connectionTitle = "RK84N RGB";
    [ObservableProperty] private string _connectionSubtitle = "Plug in USB-C to configure lighting. Saved layouts remain active on 2.4GHz and Bluetooth";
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
    [ObservableProperty] private int _lockBrightnessLevel; // 0 = Off, 1 = 20%, 2 = 40%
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

    // --- Lock Key Visual Indicators (Caps Lock & Scroll Lock) ---
    [ObservableProperty] private bool _enableCapsLockIndicator = true;
    [ObservableProperty] private string _capsLockColorHex = "#FFB900";
    [ObservableProperty] private Rk84KeyDefinition _selectedCapsLockKey = Rk84KeyMap.Keys.First(k => k.BufferIndex == 2); // Tab (Caps key itself is hardwired white on RK84)
    [ObservableProperty] private bool _enableScrollLockIndicator;
    [ObservableProperty] private string _scrollLockColorHex = "#00CC6A";
    [ObservableProperty] private Rk84KeyDefinition _selectedScrollLockKey = Rk84KeyMap.Keys.First(k => k.BufferIndex == 84);
    [ObservableProperty] private bool _isCapsLockActive;
    [ObservableProperty] private bool _isScrollLockActive;

    // --- Idle Auto-Dim ---
    [ObservableProperty] private bool _idleDimEnabled;
    [ObservableProperty] private int _idleDimMinutes = 5;
    [ObservableProperty] private int _idleDimBrightnessLevel = 1; // 20%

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

    // --- Key Blocker (Accidental Key Guard) ---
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
    [ObservableProperty] private int _themeIndex; // 0=System, 1=Dark, 2=Light

    public string CurrentThemePreference => ThemeIndex switch { 1 => "Dark", 2 => "Light", _ => "System" };
    public string TrayTooltip => IsConnected
        ? $"RK84 Lighting · {(LightingEnabled ? $"{Brightness * 20}%" : "Off")}{(EnableWindowsSync ? " · Win Sync" : "")}"
        : "RK84 Lighting · Not connected (Standby)";

    public event Action<string>? ThemeChangeRequested;
    public event Action<bool>? HotkeysEnabledChanged;
    public event Action<bool>? KeyBlockerHotkeyChanged;
    public event Action<bool, bool>? PowerStandbyChanged; // (enterEcoStandby, shouldTrimMemory)
    public event Action<string>? NavigateRequested;

    public MainViewModel()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;

        _applyDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        _applyDebounceTimer.Tick += (_, _) =>
        {
            _applyDebounceTimer.Stop();
            ApplyManualStateToHardware();
        };

        // Keeps RK84 transient 0x06 frames steady well below the firmware revert timeout (~3s) to eliminate flicker
        _transientHeartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _transientHeartbeatTimer.Tick += (_, _) => SendTransientHeartbeat();

        // Passive GetKeyState check (zero keyboard hooks, instant response)
        _lockKeyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _lockKeyTimer.Tick += (_, _) => PollLockKeys();

        // Periodic automation checks (idle dim, foreground app rules, night schedule)
        _automationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _automationTimer.Tick += (_, _) => TickAutomations();

        _document = _store.Load();
        _windowsSnapshot = DynamicLightingMapper.ReadCurrentSnapshot();

        InitializeKeyCapCollections(_document.ActiveState.PerKeyColors);
        LoadFromDocument(_document);

        _windowsWatcher.LightingOrAccentChanged += (_, snap) =>
            _dispatcher.Invoke(() => HandleWindowsSnapshotChanged(snap));
        _windowsWatcher.SessionLockedChanged += (_, locked) =>
            _dispatcher.Invoke(() => HandleSessionLock(locked));
        _windowsWatcher.SystemSuspendedChanged += (_, suspended) =>
            _dispatcher.Invoke(() => HandleSystemSleep(suspended));

        _isInitializing = false;

        _lastCapsState = LockKeyMonitor.IsCapsLockOn();
        _lastScrollState = LockKeyMonitor.IsScrollLockOn();
        IsCapsLockActive = _lastCapsState;
        IsScrollLockActive = _lastScrollState;

        RefreshDevices(autoApplyOnFind: true);
        _windowsWatcher.Start();
        UpdateTimerStates();
        UpdateWindowsSnapshotSummary();
        UpdateAutomationBanner();
        SyncLiveDeckPreview();
    }

    public void SetWindowVisible(bool visible)
    {
        _isWindowVisible = visible;
        UpdateTimerStates();
        UpdatePowerStandbyState();
        if (visible)
            SyncLiveDeckPreview();
    }

    private void UpdateTimerStates()
    {
        // When keyboard is disconnected and window is hidden, stop ALL background timers (0 wakeups/sec)
        var needLockTimer = _isWindowVisible || (IsConnected && (EnableCapsLockIndicator || EnableScrollLockIndicator));
        if (needLockTimer && !_lockKeyTimer.IsEnabled)
            _lockKeyTimer.Start();
        else if (!needLockTimer && _lockKeyTimer.IsEnabled)
            _lockKeyTimer.Stop();

        var needAutomationTimer = IsConnected && (IdleDimEnabled || NightScheduleEnabled || AppRules.Count > 0);
        if (needAutomationTimer && !_automationTimer.IsEnabled)
            _automationTimer.Start();
        else if (!needAutomationTimer && _automationTimer.IsEnabled)
            _automationTimer.Stop();
    }

    private void UpdatePowerStandbyState()
    {
        // Ultra-low-power EcoQoS standby whenever the RK84 is disconnected
        var enterEco = !IsConnected;
        var shouldTrim = enterEco && !_isWindowVisible;
        PowerStandbyChanged?.Invoke(enterEco, shouldTrim);
    }

    private void InitializeKeyCapCollections(Dictionary<int, RgbColor> savedColors)
    {
        KeyCaps.Clear();
        LiveDeckKeyCaps.Clear();
        foreach (var def in Rk84KeyMap.Keys)
        {
            var col = savedColors.TryGetValue(def.BufferIndex, out var existing)
                ? existing
                : RgbColor.WindowsBlue;
            KeyCaps.Add(new KeyCapViewModel(def, col));
            LiveDeckKeyCaps.Add(new KeyCapViewModel(def, col));
        }
    }

    private void LoadFromDocument(AppStateDocument doc)
    {
        _suppressAutoApply = true;
        try
        {
            LightingEnabled = doc.ActiveState.Enabled;
            SelectedMode = Modes.FirstOrDefault(m => m.Mode == doc.ActiveState.Mode) ?? Modes[0];
            Brightness = Math.Clamp(doc.ActiveState.Brightness, 0, 5);
            Speed = Math.Clamp(doc.ActiveState.Speed, 1, 5);
            SleepIndex = Math.Clamp(doc.ActiveState.Sleep - 1, 0, 4);
            RainbowColors = doc.ActiveState.RainbowColors;
            SetColorRgb(doc.ActiveState.SolidColor);

            EnableWindowsSync = doc.WindowsSync.EnableWindowsSync;
            MirrorDynamicLightingSettings = doc.WindowsSync.MirrorDynamicLightingSettings;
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
            BlockableKeys.Clear();
            foreach (var opt in KeyBlockerService.SupportedKeys)
            {
                var item = new BlockableKeyItemViewModel(opt, savedBlocked.Contains(opt.VirtualKeyCode))
                {
                    SelectionChangedCallback = OnBlockedKeysSelectionChanged
                };
                BlockableKeys.Add(item);
            }
            _keyBlocker.SetBlockedKeys(savedBlocked);
            _keyBlocker.SetActive(IsKeyBlockerLocked);

            StartWithWindows = AppStateStore.IsStartWithWindowsEnabled();
            StartMinimizedToTray = doc.Preferences.StartMinimizedToTray;
            MinimizeToTrayOnClose = doc.Preferences.MinimizeToTrayOnClose;
            ThemeIndex = doc.Preferences.Theme switch { "Dark" => 1, "Light" => 2, _ => 0 };

            Profiles.Clear();
            foreach (var p in doc.Profiles)
                Profiles.Add(p);

            SelectedNightProfile = Profiles.FirstOrDefault(p => p.Id == doc.NightSchedule.NightProfileId);
            NewRuleProfile = Profiles.FirstOrDefault();

            AppRules.Clear();
            foreach (var r in doc.AppRules)
                AppRules.Add(r);
        }
        finally
        {
            _suppressAutoApply = false;
        }
    }

    private void SetColorRgb(RgbColor color)
    {
        var prev = _suppressAutoApply;
        _suppressAutoApply = true;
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
            _suppressAutoApply = prev;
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

    // --- Navigation Helpers ---

    [RelayCommand]
    private void NavigateTo(string section) => NavigateRequested?.Invoke(section);

    // --- Device Discovery ---

    [RelayCommand]
    public void RefreshDevices(bool autoApplyOnFind = false)
    {
        var all = _hidService.EnumerateDevices();
        DetectedDevices.Clear();
        foreach (var d in all)
            DetectedDevices.Add(d);

        var previousPath = ActiveDevice?.DevicePath;
        var control = _hidService.FindActiveControlDevice();

        ActiveDevice = control;
        IsConnected = control is not null;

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
            _applyDebounceTimer.Stop();
            if (previousPath is not null)
                Log("Keyboard disconnected — entering low-power standby");
        }

        UpdateTimerStates();
        UpdatePowerStandbyState();
        OnPropertyChanged(nameof(TrayTooltip));
    }

    // --- Tray / Global Hotkey Actions ---

    [RelayCommand]
    public void ToggleLighting()
    {
        if (EnableWindowsSync) EnableWindowsSync = false;
        LightingEnabled = !LightingEnabled;
    }

    [RelayCommand]
    public void ToggleWindowsSync() => EnableWindowsSync = !EnableWindowsSync;

    [RelayCommand]
    public void SetQuickBrightness(string levelStr)
    {
        if (!int.TryParse(levelStr, out var level)) return;
        level = Math.Clamp(level, 0, 5);
        if (EnableWindowsSync) EnableWindowsSync = false;
        LightingEnabled = level > 0;
        Brightness = level;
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
                if (EnableWindowsSync) EnableWindowsSync = false;
                LightingEnabled = true;
                Brightness = Math.Clamp(Brightness + 1, 1, 5);
                Log($"Hotkey: brightness {Brightness * 20}%");
                break;
            case HotkeyAction.BrightnessDown:
                if (EnableWindowsSync) EnableWindowsSync = false;
                Brightness = Math.Clamp(Brightness - 1, 0, 5);
                LightingEnabled = Brightness > 0;
                Log($"Hotkey: brightness {Brightness * 20}%");
                break;
            case HotkeyAction.CycleProfile:
                if (Profiles.Count > 0)
                {
                    _cycleProfileIndex = (_cycleProfileIndex + 1) % Profiles.Count;
                    ApplyProfile(Profiles[_cycleProfileIndex]);
                    Log($"Hotkey: switched to profile '{Profiles[_cycleProfileIndex].Name}'");
                }
                break;
            case HotkeyAction.ToggleKeyBlocker:
                ToggleKeyBlockerLock();
                break;
        }
    }

    [RelayCommand]
    public void ToggleKeyBlockerLock()
    {
        if (!KeyBlockerFeatureEnabled) return;
        IsKeyBlockerLocked = !IsKeyBlockerLocked;
    }

    partial void OnKeyBlockerFeatureEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        if (!value && IsKeyBlockerLocked)
            IsKeyBlockerLocked = false;
        KeyBlockerHotkeyChanged?.Invoke(value);
        SavePreferencesToDisk();
        UpdateAutomationBanner();
    }

    partial void OnIsKeyBlockerLockedChanged(bool value)
    {
        var active = KeyBlockerFeatureEnabled && value;
        _keyBlocker.SetActive(active);
        if (_isInitializing) return;
        SavePreferencesToDisk();
        UpdateAutomationBanner();
        var activeNames = string.Join(", ", BlockableKeys.Where(k => k.IsSelected).Select(k => k.Label));
        LastSendStatus = active
            ? $"Keys blocked ({(string.IsNullOrEmpty(activeNames) ? "none" : activeNames)})"
            : "Keys unlocked";
        Log(active ? $"Key blocker ON: {activeNames}" : "Key blocker OFF");
    }

    private void OnBlockedKeysSelectionChanged()
    {
        if (_isInitializing) return;
        var selected = BlockableKeys.Where(k => k.IsSelected).Select(k => k.VirtualKeyCode).ToList();
        _keyBlocker.SetBlockedKeys(selected);
        SavePreferencesToDisk();
        UpdateAutomationBanner();
    }

    // --- Lighting Property Change Hooks ---

    partial void OnLightingEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(TrayTooltip));
        SyncLiveDeckPreview();
        if (_isInitializing || _suppressAutoApply) return;
        if (EnableWindowsSync) EnableWindowsSync = false;
        ScheduleManualApply();
    }

    partial void OnSelectedModeChanged(Rk84ModeInfo value)
    {
        OnPropertyChanged(nameof(ShowColorControls));
        OnPropertyChanged(nameof(ShowSpeedControls));
        OnPropertyChanged(nameof(ShowRainbowToggle));
        SyncLiveDeckPreview();

        if (_isInitializing || _suppressAutoApply) return;
        if (EnableWindowsSync) EnableWindowsSync = false;
        ScheduleManualApply();
    }

    partial void OnBrightnessChanged(int value)
    {
        OnPropertyChanged(nameof(BrightnessDisplay));
        OnPropertyChanged(nameof(TrayTooltip));
        SyncLiveDeckPreview();
        if (_isInitializing || _suppressAutoApply) return;
        if (EnableWindowsSync) EnableWindowsSync = false;
        ScheduleManualApply();
    }

    partial void OnSpeedChanged(int value)
    {
        if (_isInitializing || _suppressAutoApply) return;
        if (EnableWindowsSync) EnableWindowsSync = false;
        ScheduleManualApply();
    }

    partial void OnSleepIndexChanged(int value)
    {
        if (_isInitializing || _suppressAutoApply) return;
        ScheduleManualApply();
    }

    partial void OnRainbowColorsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowColorControls));
        SyncLiveDeckPreview();
        if (_isInitializing || _suppressAutoApply) return;
        if (EnableWindowsSync) EnableWindowsSync = false;
        ScheduleManualApply();
    }

    partial void OnRedChanged(int value) => OnRgbSliderChanged();
    partial void OnGreenChanged(int value) => OnRgbSliderChanged();
    partial void OnBlueChanged(int value) => OnRgbSliderChanged();

    private void OnRgbSliderChanged()
    {
        if (_isInitializing || _suppressAutoApply) return;
        HexColor = CurrentSolidColor.ToHex();
        OnPropertyChanged(nameof(CurrentSolidColor));
        SyncLiveDeckPreview();
        if (EnableWindowsSync) EnableWindowsSync = false;
        ScheduleManualApply();
    }

    [RelayCommand]
    private void SelectSwatch(string hex)
    {
        var rgb = RgbColor.FromHex(hex);
        _suppressAutoApply = true;
        SetColorRgb(rgb);
        RainbowColors = false;
        _suppressAutoApply = false;
        SyncLiveDeckPreview();

        if (EnableWindowsSync) EnableWindowsSync = false;
        ScheduleManualApply();
    }

    [RelayCommand]
    private void ApplyHexColor(string? hexInput)
    {
        if (string.IsNullOrWhiteSpace(hexInput)) return;
        var rgb = RgbColor.FromHex(hexInput, CurrentSolidColor);
        _suppressAutoApply = true;
        SetColorRgb(rgb);
        RainbowColors = false;
        _suppressAutoApply = false;
        SyncLiveDeckPreview();
        if (EnableWindowsSync) EnableWindowsSync = false;
        ScheduleManualApply();
    }

    [RelayCommand]
    private void UseWindowsAccentForManual()
    {
        var accent = DynamicLightingMapper.ReadSystemAccentColor();
        _suppressAutoApply = true;
        SetColorRgb(accent);
        RainbowColors = false;
        _suppressAutoApply = false;
        SyncLiveDeckPreview();
        if (EnableWindowsSync) EnableWindowsSync = false;
        ScheduleManualApply();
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
            SyncLiveDeckPreview();

        if (LivePreviewPerKey && ActiveDevice is not null)
            SendPerKeyTransientPreview();
    }

    [RelayCommand]
    private void FillPerKeyZone(string zone)
    {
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
            SyncLiveDeckPreview();

        if (LivePreviewPerKey && ActiveDevice is not null)
            SendPerKeyTransientPreview();
    }

    [RelayCommand]
    private void SavePerKeyToKeyboard()
    {
        StopTransientHeartbeat();
        if (EnableWindowsSync) EnableWindowsSync = false;

        _suppressAutoApply = true;
        SelectedMode = Modes.First(m => m.Mode == Rk84LightMode.Custom);
        LightingEnabled = true;
        _suppressAutoApply = false;

        var state = BuildCurrentStateFromUi();
        SaveStateToDisk(state);
        SyncLiveDeckPreview();

        if (ActiveDevice is null)
        {
            LastSendStatus = "Saved locally — connect USB-C to write to keyboard";
            HasUnsavedPerKeyChanges = false;
            return;
        }

        var result = _hidService.SendLightingState(ActiveDevice, state);
        if (result.Success)
        {
            HasUnsavedPerKeyChanges = false;
            LastSendStatus = $"Saved 84-key layout to keyboard ({result.PacketsSent} packets)";
            Log($"Saved persistent per-key layout ({result.PacketsSent} packets)");
            ReapplyLockKeyOverlayIfNeeded();
        }
        else
        {
            LastSendStatus = $"HID error: {result.ErrorMessage}";
            Log($"Error: {result.ErrorMessage}");
        }
    }

    private void SendPerKeyTransientPreview()
    {
        if (ActiveDevice is null) return;
        var map = KeyCaps.ToDictionary(k => k.BufferIndex, k => k.Color);
        ApplyLockKeyColorsToFrame(map);
        var scale = Math.Clamp(Brightness / 5.0, 0.2, 1.0);
        var res = _hidService.SendTransientPerKey(ActiveDevice, map, scale);
        if (res.Success)
            LastSendStatus = "Live preview active — save to persist";
    }

    // --- Lock Key Indicators (Caps Lock & Scroll Lock) ---

    partial void OnEnableCapsLockIndicatorChanged(bool value) => OnLockIndicatorConfigChanged(IsCapsLockActive);
    partial void OnCapsLockColorHexChanged(string value)
    {
        if (IsValidHexColor(value)) OnLockIndicatorConfigChanged(EnableCapsLockIndicator && IsCapsLockActive);
    }
    partial void OnSelectedCapsLockKeyChanged(Rk84KeyDefinition value) => OnLockIndicatorConfigChanged(EnableCapsLockIndicator && IsCapsLockActive);
    partial void OnEnableScrollLockIndicatorChanged(bool value) => OnLockIndicatorConfigChanged(IsScrollLockActive);
    partial void OnScrollLockColorHexChanged(string value)
    {
        if (IsValidHexColor(value)) OnLockIndicatorConfigChanged(EnableScrollLockIndicator && IsScrollLockActive);
    }
    partial void OnSelectedScrollLockKeyChanged(Rk84KeyDefinition value) => OnLockIndicatorConfigChanged(EnableScrollLockIndicator && IsScrollLockActive);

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

    [RelayCommand]
    private void SelectCapsColorSwatch(string hex) => CapsLockColorHex = hex;

    [RelayCommand]
    private void SelectScrollColorSwatch(string hex) => ScrollLockColorHex = hex;

    private void OnLockIndicatorConfigChanged(bool indicatorIsCurrentlyActive)
    {
        if (_isInitializing) return;
        SavePreferencesToDisk();
        UpdateTimerStates();
        SyncLiveDeckPreview();

        if (ShouldUseContinuousZeroFlickerFrame)
        {
            // Seamless in-place update without any hardware mode reset
            SendLiveCompositeFrame();
        }
        else if (indicatorIsCurrentlyActive && HasActiveLockIndicatorOverlay)
        {
            SendLiveCompositeFrame();
        }
        else if (!HasActiveLockIndicatorOverlay && _transientActive && !EnableWindowsSync)
        {
            StopTransientHeartbeat();
            ApplyEffectiveLighting();
        }
    }

    private bool HasActiveLockIndicatorOverlay =>
        (EnableCapsLockIndicator && IsCapsLockActive) ||
        (EnableScrollLockIndicator && IsScrollLockActive);

    /// <summary>
    /// Keeps the RK84 smoothly inside its double-buffered transient 0x06 frame mode while a lock indicator
    /// is enabled on a static/per-key layout, eliminating hardware mode-switch flicker on Caps/Scroll Lock toggles.
    /// </summary>
    private bool ShouldUseContinuousZeroFlickerFrame =>
        (EnableCapsLockIndicator || EnableScrollLockIndicator) &&
        !RainbowColors &&
        (SelectedMode.Mode == Rk84LightMode.Steady || SelectedMode.Mode == Rk84LightMode.Custom);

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
        IsCapsLockActive = caps;
        IsScrollLockActive = scroll;

        SyncLiveDeckPreview();

        // Strictly isolate each lock key: pressing a disabled indicator key never touches the keyboard
        var enabledIndicatorChanged =
            (capsChanged && EnableCapsLockIndicator) ||
            (scrollChanged && EnableScrollLockIndicator);

        if (!enabledIndicatorChanged)
            return;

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

    private void ApplyLockKeyColorsToFrame(Dictionary<int, RgbColor> frame)
    {
        if (EnableCapsLockIndicator && IsCapsLockActive && SelectedCapsLockKey is not null)
            frame[SelectedCapsLockKey.BufferIndex] = RgbColor.FromHex(CapsLockColorHex, new RgbColor(255, 185, 0));

        if (EnableScrollLockIndicator && IsScrollLockActive && SelectedScrollLockKey is not null)
            frame[SelectedScrollLockKey.BufferIndex] = RgbColor.FromHex(ScrollLockColorHex, new RgbColor(0, 204, 106));
    }

    private Dictionary<int, RgbColor> BuildBaseKeyFrameForOverlay()
    {
        var frame = new Dictionary<int, RgbColor>(Rk84KeyMap.Keys.Count);

        if (SelectedMode.Mode == Rk84LightMode.Custom)
        {
            foreach (var kc in KeyCaps)
                frame[kc.BufferIndex] = LightingEnabled ? kc.Color : RgbColor.Black;
        }
        else if (!LightingEnabled)
        {
            foreach (var k in Rk84KeyMap.Keys)
                frame[k.BufferIndex] = RgbColor.Black;
        }
        else if (RainbowColors)
        {
            // Clean spectrum sweep across columns for preview & indicator background
            foreach (var k in Rk84KeyMap.Keys)
            {
                var hue = (k.X / Rk84KeyMap.TotalUnitsWidth) * 300.0;
                frame[k.BufferIndex] = HsvToRgb(hue, 0.85, 1.0);
            }
        }
        else
        {
            var col = CurrentSolidColor;
            foreach (var k in Rk84KeyMap.Keys)
                frame[k.BufferIndex] = col;
        }

        return frame;
    }

    private void SendLiveCompositeFrame()
    {
        if (_isLocked || _isSuspended || _isIdleDimmed || ActiveDevice is null)
            return;

        var frame = BuildBaseKeyFrameForOverlay();
        var scale = LightingEnabled ? Math.Clamp(Brightness / 5.0, 0.2, 1.0) : 0.0;
        if (scale < 0.999)
        {
            foreach (var key in frame.Keys.ToList())
                frame[key] = frame[key].Scale(scale);
        }

        // Indicator LEDs stay bright and clearly visible even when deck is dim/off
        ApplyLockKeyColorsToFrame(frame);

        _lastTransientFrame = frame;
        _lastTransientScale = 1.0;

        var res = _hidService.SendTransientPerKey(ActiveDevice, frame, 1.0);
        if (res.Success)
        {
            _transientActive = true;
            _transientHeartbeatTimer.Start();
        }
    }

    private void ReapplyLockKeyOverlayIfNeeded()
    {
        if (ShouldUseContinuousZeroFlickerFrame || HasActiveLockIndicatorOverlay)
            SendLiveCompositeFrame();
    }

    private void SyncLiveDeckPreview()
    {
        if (!_isWindowVisible || LiveDeckKeyCaps.Count == 0) return;

        var frame = BuildBaseKeyFrameForOverlay();
        var scale = LightingEnabled ? Math.Clamp(Brightness / 5.0, 0.18, 1.0) : 0.0;
        if (scale < 0.999)
        {
            foreach (var key in frame.Keys.ToList())
                frame[key] = frame[key].Scale(scale);
        }

        ApplyLockKeyColorsToFrame(frame);

        foreach (var kc in LiveDeckKeyCaps)
        {
            kc.Color = frame.TryGetValue(kc.BufferIndex, out var c) ? c : RgbColor.Black;
        }
    }

    // --- Windows 11 Integration ---

    partial void OnEnableWindowsSyncChanged(bool value)
    {
        OnPropertyChanged(nameof(TrayTooltip));
        if (_isInitializing) return;
        SavePreferencesToDisk();
        if (value)
            ApplyEffectiveLighting();
        else
            StopTransientHeartbeat();
    }

    partial void OnMirrorDynamicLightingSettingsChanged(bool value)
    {
        OnPropertyChanged(nameof(SyncModeIndex));
        if (_isInitializing) return;
        SavePreferencesToDisk();
        UpdateWindowsSnapshotSummary();
        if (EnableWindowsSync) ApplyEffectiveLighting();
    }

    partial void OnTurnOffOnLockChanged(bool value) { if (!_isInitializing) SavePreferencesToDisk(); }
    partial void OnLockBrightnessLevelChanged(int value) { if (!_isInitializing) SavePreferencesToDisk(); }
    partial void OnTurnOffOnSleepChanged(bool value) { if (!_isInitializing) SavePreferencesToDisk(); }

    [RelayCommand]
    private void SyncWithWindowsNow()
    {
        WindowsSnapshot = DynamicLightingMapper.ReadCurrentSnapshot();
        UpdateWindowsSnapshotSummary();
        EnableWindowsSync = true;
        ApplyEffectiveLighting();
    }

    [RelayCommand]
    private void SwitchToManualMode()
    {
        EnableWindowsSync = false;
        StopTransientHeartbeat();
    }

    [RelayCommand]
    private void OpenWindowsDynamicLightingSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:personalization-lighting") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"Unable to open Windows Settings: {ex.Message}");
        }
    }

    private void HandleWindowsSnapshotChanged(DynamicLightingSnapshot snap)
    {
        WindowsSnapshot = snap;
        UpdateWindowsSnapshotSummary();

        if (ThemeIndex == 0)
            ThemeChangeRequested?.Invoke("System");

        if (IsConnected && EnableWindowsSync && !_isLocked && !_isSuspended && !_isIdleDimmed)
            ApplyEffectiveLighting();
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

    // --- Automation Tick (Idle Auto-Dim, Night Schedule, Per-App Auto-Profiles) ---

    partial void OnIdleDimEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        SavePreferencesToDisk();
        UpdateTimerStates();
        if (!value && _isIdleDimmed)
        {
            _isIdleDimmed = false;
            ApplyEffectiveLighting();
        }
    }

    partial void OnIdleDimMinutesChanged(int value) { if (!_isInitializing) SavePreferencesToDisk(); }
    partial void OnIdleDimBrightnessLevelChanged(int value) { if (!_isInitializing) SavePreferencesToDisk(); }

    partial void OnNightScheduleEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        SavePreferencesToDisk();
        UpdateTimerStates();
        EvaluateNightSchedule(forceReapply: true);
    }

    partial void OnNightStartHourChanged(int value) { if (!_isInitializing) { SavePreferencesToDisk(); EvaluateNightSchedule(forceReapply: true); } }
    partial void OnNightEndHourChanged(int value) { if (!_isInitializing) { SavePreferencesToDisk(); EvaluateNightSchedule(forceReapply: true); } }
    partial void OnNightBrightnessLevelChanged(int value) { if (!_isInitializing) { SavePreferencesToDisk(); EvaluateNightSchedule(forceReapply: true); } }
    partial void OnSelectedNightProfileChanged(SavedLightingProfile? value) { if (!_isInitializing) { SavePreferencesToDisk(); EvaluateNightSchedule(forceReapply: true); } }

    partial void OnGlobalHotkeysEnabledChanged(bool value)
    {
        if (_isInitializing) return;
        SavePreferencesToDisk();
        HotkeysEnabledChanged?.Invoke(value);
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
        SavePreferencesToDisk();
        UpdateTimerStates();
        Log($"Added app rule: {proc} -> {NewRuleProfile.Name}");
    }

    [RelayCommand]
    private void DeleteAppRule(AppProfileRule? rule)
    {
        if (rule is null) return;
        AppRules.Remove(rule);
        SavePreferencesToDisk();
        UpdateTimerStates();
    }

    public string GetProfileNameById(string? id)
        => Profiles.FirstOrDefault(p => p.Id == id)?.Name ?? "Dim current lighting";

    private void TickAutomations()
    {
        if (_isLocked || _isSuspended) return;

        // 1. Idle Auto-Dim
        if (IdleDimEnabled)
        {
            var idle = IdleTimeMonitor.GetSystemIdleTime();
            var threshold = TimeSpan.FromMinutes(Math.Clamp(IdleDimMinutes, 1, 60));
            if (!_isIdleDimmed && idle >= threshold)
            {
                _isIdleDimmed = true;
                ApplyDimOverride(IdleDimBrightnessLevel, $"Idle for {IdleDimMinutes}m");
                UpdateAutomationBanner();
                return;
            }
            if (_isIdleDimmed && idle < TimeSpan.FromSeconds(3))
            {
                _isIdleDimmed = false;
                Log("Input detected — restoring lighting from idle dim");
                ApplyEffectiveLighting();
                UpdateAutomationBanner();
            }
        }

        if (_isIdleDimmed) return;

        // 2. Per-App Auto-Profiles
        if (AppRules.Count > 0)
        {
            var activeProc = ForegroundAppMonitor.GetActiveProcessName();
            var matched = string.IsNullOrWhiteSpace(activeProc)
                ? null
                : AppRules.FirstOrDefault(r =>
                    r.Enabled && string.Equals(r.ProcessName, activeProc, StringComparison.OrdinalIgnoreCase));

            if (matched is not null && matched.Id != _activeAppRuleId)
            {
                var targetProfile = Profiles.FirstOrDefault(p => p.Id == matched.ProfileId);
                if (targetProfile is not null)
                {
                    if (_activeAppRuleId is null)
                    {
                        _stateBeforeAppRule = BuildCurrentStateFromUi();
                        _windowsSyncBeforeAppRule = EnableWindowsSync;
                    }
                    _activeAppRuleId = matched.Id;
                    ApplyProfileStateTransiently(targetProfile.State, $"App rule: {matched.ProcessName} -> {targetProfile.Name}");
                    UpdateAutomationBanner();
                }
            }
            else if (matched is null && _activeAppRuleId is not null)
            {
                _activeAppRuleId = null;
                if (_windowsSyncBeforeAppRule)
                {
                    _suppressAutoApply = true;
                    EnableWindowsSync = true;
                    _suppressAutoApply = false;
                    ApplyEffectiveLighting();
                }
                else if (_stateBeforeAppRule is not null)
                {
                    ApplyProfileStateTransiently(_stateBeforeAppRule, "Restored lighting after leaving app");
                }
                _stateBeforeAppRule = null;
                UpdateAutomationBanner();
            }
        }

        // 3. Night Schedule
        EvaluateNightSchedule(forceReapply: false);
    }

    private void EvaluateNightSchedule(bool forceReapply)
    {
        var shouldBeNight = NightScheduleEnabled &&
                            NightScheduleEvaluator.IsWithinSchedule(DateTime.Now.TimeOfDay, NightStartHour, NightEndHour);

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
        if (_isIdleDimmed) parts.Add($"Idle dim ({DimBrightnessOptions[Math.Clamp(IdleDimBrightnessLevel, 0, 2)]})");
        if (_activeAppRuleId is not null)
        {
            var rule = AppRules.FirstOrDefault(r => r.Id == _activeAppRuleId);
            if (rule is not null) parts.Add($"App profile active ({rule.ProcessName})");
        }
        if (_isNightActive) parts.Add($"Night schedule active ({NightStartHour:D2}:00–{NightEndHour:D2}:00)");
        if (KeyBlockerFeatureEnabled && IsKeyBlockerLocked)
        {
            var keys = string.Join(", ", BlockableKeys.Where(k => k.IsSelected).Select(k => k.Label));
            if (!string.IsNullOrEmpty(keys))
                parts.Add($"Keys blocked ({keys})");
        }

        ActiveAutomationBanner = string.Join(" · ", parts);
        OnPropertyChanged(nameof(HasActiveAutomationBanner));
    }

    private void ApplyProfileStateTransiently(Rk84LightingState target, string reason)
    {
        _suppressAutoApply = true;
        try
        {
            LightingEnabled = target.Enabled;
            SelectedMode = Modes.FirstOrDefault(m => m.Mode == target.Mode) ?? Modes[0];
            Brightness = Math.Clamp(target.Brightness, 0, 5);
            Speed = Math.Clamp(target.Speed, 1, 5);
            RainbowColors = target.RainbowColors;
            SetColorRgb(target.SolidColor);
            if (target.PerKeyColors.Count > 0)
            {
                foreach (var kc in KeyCaps)
                    kc.Color = target.PerKeyColors.TryGetValue(kc.BufferIndex, out var c) ? c : RgbColor.Black;
            }
        }
        finally
        {
            _suppressAutoApply = false;
        }

        SyncLiveDeckPreview();
        if (ActiveDevice is not null)
        {
            var res = _hidService.SendLightingState(ActiveDevice, target);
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
        if (ActiveDevice is null) return;

        var dimState = BuildCurrentStateFromUi();
        dimState.Brightness = Math.Clamp(targetBrightness, 0, 5);
        dimState.Enabled = dimState.Brightness > 0;
        _hidService.SendLightingState(ActiveDevice, dimState);
        LastSendStatus = $"{reason} · {dimState.Brightness * 20}%";
        Log($"{reason} -> brightness {dimState.Brightness * 20}%");
    }

    // --- Lock & Sleep Handlers ---

    private void HandleSessionLock(bool locked)
    {
        if (!TurnOffOnLock) return;
        _isLocked = locked;

        if (locked)
        {
            ApplyDimOverride(LockBrightnessLevel, "PC locked");
        }
        else
        {
            Log("PC unlocked — restoring keyboard lighting");
            ApplyEffectiveLighting();
        }
    }

    private void HandleSystemSleep(bool sleeping)
    {
        if (!TurnOffOnSleep) return;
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

    // --- Effective Lighting Pipeline ---

    private void ApplyEffectiveLighting()
    {
        if (_isLocked || _isSuspended || _isIdleDimmed) return;

        if (_isNightActive && SelectedNightProfile is not null)
        {
            var nightState = SelectedNightProfile.State.Clone();
            nightState.Brightness = Math.Min(nightState.Brightness, Math.Clamp(NightBrightnessLevel, 0, 5));
            nightState.Enabled = nightState.Brightness > 0;
            ApplyProfileStateTransiently(nightState, $"Night schedule · {SelectedNightProfile.Name}");
            return;
        }

        if (EnableWindowsSync)
            ApplyWindowsSyncToHardware();
        else
            ApplyManualStateToHardware();
    }

    private void ApplyWindowsSyncToHardware()
    {
        var mapped = DynamicLightingMapper.MapToRk84State(
            WindowsSnapshot,
            accentColorOnly: !MirrorDynamicLightingSettings,
            sleepLevel: SleepIndex + 1);

        if (_isNightActive)
        {
            mapped.Brightness = Math.Min(mapped.Brightness, Math.Clamp(NightBrightnessLevel, 0, 5));
            mapped.Enabled = mapped.Enabled && mapped.Brightness > 0;
        }

        _suppressAutoApply = true;
        try
        {
            LightingEnabled = mapped.Enabled;
            SelectedMode = Modes.FirstOrDefault(m => m.Mode == mapped.Mode) ?? Modes[0];
            Brightness = mapped.Brightness;
            Speed = mapped.Speed;
            RainbowColors = mapped.RainbowColors;
            SetColorRgb(mapped.SolidColor);
        }
        finally
        {
            _suppressAutoApply = false;
        }

        SyncLiveDeckPreview();

        if (ActiveDevice is null)
        {
            LastSendStatus = "Windows Sync ready — waiting for USB-C";
            return;
        }

        // Flash-safe transient sync is always enabled for solid/accent Windows Sync updates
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
            var res = _hidService.SendLightingState(ActiveDevice, mapped);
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

        OnPropertyChanged(nameof(TrayTooltip));
    }

    private void SendTransientHeartbeat()
    {
        if (!_transientActive || _isLocked || _isSuspended || _isIdleDimmed || ActiveDevice is null)
        {
            StopTransientHeartbeat();
            return;
        }

        _hidService.SendTransientPerKey(ActiveDevice, _lastTransientFrame, _lastTransientScale);
    }

    private void StopTransientHeartbeat()
    {
        _transientActive = false;
        _transientHeartbeatTimer.Stop();
    }

    private void ScheduleManualApply()
    {
        StopTransientHeartbeat();
        _applyDebounceTimer.Stop();
        _applyDebounceTimer.Start();
    }

    private void ApplyManualStateToHardware()
    {
        var state = BuildCurrentStateFromUi();
        SaveStateToDisk(state);

        if (_isNightActive)
        {
            state.Brightness = Math.Min(state.Brightness, Math.Clamp(NightBrightnessLevel, 0, 5));
            state.Enabled = state.Enabled && state.Brightness > 0;
        }

        SyncLiveDeckPreview();

        if (ActiveDevice is null)
        {
            LastSendStatus = "Saved locally — connect USB-C to apply";
            return;
        }

        var result = _hidService.SendLightingState(ActiveDevice, state);
        if (result.Success)
        {
            LastSendStatus = $"Applied {SelectedMode.Name} ({result.PacketsSent} pkt)";
            Log($"Applied: {SelectedMode.Name}, Bright={state.Brightness}/5, Color={state.SolidColor.ToHex()}");
            ReapplyLockKeyOverlayIfNeeded();
        }
        else
        {
            LastSendStatus = $"HID error: {result.ErrorMessage}";
            Log($"Error: {result.ErrorMessage}");
        }

        OnPropertyChanged(nameof(TrayTooltip));
    }

    private Rk84LightingState BuildCurrentStateFromUi()
    {
        return new Rk84LightingState
        {
            Enabled = LightingEnabled,
            Mode = SelectedMode.Mode,
            Brightness = Brightness,
            Speed = Speed,
            Sleep = SleepIndex + 1,
            RainbowColors = RainbowColors,
            SolidColor = CurrentSolidColor,
            PerKeyColors = KeyCaps.ToDictionary(k => k.BufferIndex, k => k.Color)
        };
    }

    // --- Profiles (Save / Apply / Delete / Export / Import) ---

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
        _document.Profiles = Profiles.ToList();
        _store.Save(_document);

        NewProfileName = string.Empty;
        NewProfileDescription = string.Empty;
        Log($"Saved profile '{profile.Name}'");
    }

    [RelayCommand]
    private void ApplyProfile(SavedLightingProfile? profile)
    {
        if (profile is null) return;
        StopTransientHeartbeat();
        if (EnableWindowsSync) EnableWindowsSync = false;

        _suppressAutoApply = true;
        try
        {
            LightingEnabled = profile.State.Enabled;
            SelectedMode = Modes.FirstOrDefault(m => m.Mode == profile.State.Mode) ?? Modes[0];
            Brightness = Math.Clamp(profile.State.Brightness, 0, 5);
            Speed = Math.Clamp(profile.State.Speed, 1, 5);
            SleepIndex = Math.Clamp(profile.State.Sleep - 1, 0, 4);
            RainbowColors = profile.State.RainbowColors;
            SetColorRgb(profile.State.SolidColor);

            if (profile.State.PerKeyColors.Count > 0)
            {
                foreach (var kc in KeyCaps)
                {
                    kc.Color = profile.State.PerKeyColors.TryGetValue(kc.BufferIndex, out var c)
                        ? c
                        : RgbColor.Black;
                }
            }
        }
        finally
        {
            _suppressAutoApply = false;
        }

        ApplyManualStateToHardware();
        HasUnsavedPerKeyChanges = false;
        Log($"Applied profile '{profile.Name}'");
    }

    [RelayCommand]
    private void DeleteProfile(SavedLightingProfile? profile)
    {
        if (profile is null) return;
        if (ReferenceEquals(_editingTargetProfile, profile))
            CancelEditProfile();
        Profiles.Remove(profile);
        _document.Profiles = Profiles.ToList();
        _store.Save(_document);
        Log($"Deleted profile '{profile.Name}'");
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
            Id = _editingTargetProfile.Id, // Preserve Id so Night Schedule & App Rules stay linked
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

        _document.Profiles = Profiles.ToList();
        _store.Save(_document);

        LastSendStatus = $"Updated profile '{updated.Name}'";
        Log($"Updated profile '{updated.Name}'");
        CancelEditProfile();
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
            Log($"Exported profile '{profile.Name}' to {dialog.FileName}");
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
                    _document.Profiles = Profiles.ToList();
                    _store.Save(_document);
                    LastSendStatus = $"Imported '{imported.Name}'";
                    Log($"Imported profile '{imported.Name}'");
                }
            }
            catch (Exception ex)
            {
                LastSendStatus = "Invalid profile file";
                Log($"Import failed: {ex.Message}");
            }
        }
    }

    // --- Preferences ---

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_isInitializing) return;
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exe))
            AppStateStore.SetStartWithWindows(value, exe, StartMinimizedToTray);
        SavePreferencesToDisk();
    }

    partial void OnStartMinimizedToTrayChanged(bool value)
    {
        if (_isInitializing) return;
        if (StartWithWindows)
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
                AppStateStore.SetStartWithWindows(true, exe, value);
        }
        SavePreferencesToDisk();
    }

    partial void OnMinimizeToTrayOnCloseChanged(bool value)
    {
        if (!_isInitializing) SavePreferencesToDisk();
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (_isInitializing) return;
        ThemeChangeRequested?.Invoke(CurrentThemePreference);
        SavePreferencesToDisk();
    }

    private void SaveStateToDisk(Rk84LightingState state)
    {
        _document.ActiveState = state;
        _store.Save(_document);
    }

    private void SavePreferencesToDisk()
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
        _document.Preferences.Theme = CurrentThemePreference;
        _store.Save(_document);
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

    private void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        DiagnosticLogs.Insert(0, line);
        while (DiagnosticLogs.Count > 35)
            DiagnosticLogs.RemoveAt(DiagnosticLogs.Count - 1);
    }

    public void Dispose()
    {
        _applyDebounceTimer.Stop();
        _transientHeartbeatTimer.Stop();
        _lockKeyTimer.Stop();
        _automationTimer.Stop();
        _keyBlocker.Dispose();
        _windowsWatcher.Dispose();
    }
}
