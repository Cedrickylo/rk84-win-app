using System.Text.Json;
using System.Text.Json.Serialization;
using RK84Lighting.Core.Hid;
using RK84Lighting.Core.Models;
using RK84Lighting.Core.Storage;
using RK84Lighting.Core.Updates;
using RK84Lighting.Core.WindowsSync;

namespace RK84Lighting.Core.Ipc;

public static class IpcConstants
{
    public const string PipeName = "RK84Lighting_IPC_v1";
    public const string ServiceMutexName = "Local\\RK84Lighting_Service_Mutex_v1";
    public const string ServiceReadyEventName = "Local\\RK84Lighting_Service_Ready_v1";
    public const string UiMutexName = "Local\\RK84Lighting_UI_Mutex_v1";
    public const string UiActivateEventName = "Local\\RK84Lighting_UI_Activate_v1";
    public const string UiShowUpdateEventName = "Local\\RK84Lighting_UI_ShowUpdate_v1";
}

public enum IpcCommandType
{
    GetSnapshot,
    RefreshDevices,
    ApplyManualState,
    SendPerKeyPreview,
    SavePerKeyToKeyboard,
    UpdateDocumentConfig,
    ApplyProfile,
    ToggleLighting,
    ToggleWindowsSync,
    ToggleKeyBlocker,
    SetQuickBrightness,
    SyncWithWindowsNow,
    SwitchToManualMode,
    CheckForUpdatesNow,
    DownloadAndInstallUpdate,
    CancelUpdateDownload,
    SkipUpdateVersion,
    DismissUpdateBanner,
    ShutdownService
}

public sealed class IpcCommand
{
    public IpcCommandType Type { get; set; }
    public Rk84LightingState? LightingState { get; set; }
    public Dictionary<int, RgbColor>? PerKeyColors { get; set; }
    public int IntValue { get; set; }
    public string? StringValue { get; set; }
    public AppStateDocument? Document { get; set; }
}

public sealed class EngineSnapshot
{
    public int ServiceProcessId { get; set; }
    public AppStateDocument Document { get; set; } = new();
    public Rk84DeviceInfo? ActiveDevice { get; set; }
    public List<Rk84DeviceInfo> DetectedDevices { get; set; } = new();
    public bool IsConnected { get; set; }
    public string ConnectionTitle { get; set; } = "RK84N RGB";
    public string ConnectionSubtitle { get; set; } = string.Empty;
    public string LastSendStatus { get; set; } = "Ready";
    public string ActiveAutomationBanner { get; set; } = string.Empty;
    public DynamicLightingSnapshot? WindowsSnapshot { get; set; }
    public bool IsWindowsTransparencyEnabled { get; set; } = true;
    public bool IsEnergySaverActive { get; set; }
    public bool IsCapsLockActive { get; set; }
    public bool IsScrollLockActive { get; set; }
    public bool HasUnsavedPerKeyChanges { get; set; }
    public Dictionary<int, RgbColor> LiveDeckColors { get; set; } = new();
    public List<string> DiagnosticLogs { get; set; } = new();
    public UpdateStatusSnapshot UpdateStatus { get; set; } = new();
}

[JsonSourceGenerationOptions(WriteIndented = false, UseStringEnumConverter = true)]
[JsonSerializable(typeof(IpcCommand))]
[JsonSerializable(typeof(EngineSnapshot))]
public sealed partial class IpcJsonContext : JsonSerializerContext;

public static class IpcSerializer
{
    public static string SerializeCommand(IpcCommand command)
        => JsonSerializer.Serialize(command, IpcJsonContext.Default.IpcCommand);

    public static IpcCommand? DeserializeCommand(string json)
        => JsonSerializer.Deserialize(json, IpcJsonContext.Default.IpcCommand);

    public static string SerializeSnapshot(EngineSnapshot snapshot)
        => JsonSerializer.Serialize(snapshot, IpcJsonContext.Default.EngineSnapshot);

    public static EngineSnapshot? DeserializeSnapshot(string json)
        => JsonSerializer.Deserialize(json, IpcJsonContext.Default.EngineSnapshot);
}
