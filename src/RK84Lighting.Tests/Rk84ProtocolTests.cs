using RK84Lighting.Core.Automation;
using RK84Lighting.Core.Hid;
using RK84Lighting.Core.Ipc;
using RK84Lighting.Core.Layout;
using RK84Lighting.Core.Models;
using RK84Lighting.Core.Storage;
using RK84Lighting.Core.WindowsSync;
using Xunit;
using Xunit.Abstractions;

namespace RK84Lighting.Tests;

public class Rk84ProtocolTests
{
    private readonly ITestOutputHelper _output;

    public Rk84ProtocolTests(ITestOutputHelper output) => _output = output;
    [Fact]
    public void KeyMap_Has84Keys_AndEveryRowIs16UnitsWide()
    {
        Assert.Equal(84, Rk84KeyMap.Keys.Count);
        Assert.Equal(84, Rk84KeyMap.Keys.Select(k => k.BufferIndex).Distinct().Count());

        for (var row = 0; row < Rk84KeyMap.TotalRows; row++)
        {
            var rowWidth = Rk84KeyMap.Keys.Where(k => k.Row == row).Sum(k => k.Width);
            Assert.Equal(Rk84KeyMap.TotalUnitsWidth, rowWidth, precision: 3);
        }
    }

    [Fact]
    public void BuildStandardLightReport_EncodesExactHeaderAndColor()
    {
        var state = new Rk84LightingState
        {
            Enabled = true,
            Mode = Rk84LightMode.Steady,
            Brightness = 4,
            Speed = 3,
            Sleep = 5,
            RainbowColors = false,
            SolidColor = new RgbColor(0x12, 0x34, 0x56)
        };

        var packet = Rk84Protocol.BuildStandardLightReport(state);

        Assert.Equal(65, packet.Length);
        Assert.Equal(0x0A, packet[0]);
        Assert.Equal(0x01, packet[1]);
        Assert.Equal(0x01, packet[2]);
        Assert.Equal(0x02, packet[3]);
        Assert.Equal(0x29, packet[4]);
        Assert.Equal((byte)Rk84LightMode.Steady, packet[5]);
        Assert.Equal(0x00, packet[6]);
        Assert.Equal(3, packet[7]);
        Assert.Equal(4, packet[8]);
        Assert.Equal(0x12, packet[9]);
        Assert.Equal(0x34, packet[10]);
        Assert.Equal(0x56, packet[11]);
        Assert.Equal(0x00, packet[12]);
        Assert.Equal(5, packet[13]);
    }

    [Fact]
    public void BuildStandardLightReport_DisabledSetsBrightnessToZero()
    {
        var state = new Rk84LightingState
        {
            Enabled = false,
            Brightness = 5,
            Mode = Rk84LightMode.Breathing
        };

        var packet = Rk84Protocol.BuildStandardLightReport(state);
        Assert.Equal(0, packet[8]);
    }

    [Fact]
    public void BuildPersistentPerKeyReports_Produces8PacketsWithCorrectHeadersAndEscTriplet()
    {
        var state = new Rk84LightingState
        {
            Enabled = true,
            Mode = Rk84LightMode.Custom,
            Brightness = 5,
            PerKeyColors = new Dictionary<int, RgbColor>
            {
                [0] = new RgbColor(255, 10, 20),  // Esc -> first triplet at packet[1] bytes 6,7,8
                [1] = new RgbColor(30, 40, 50)    // `   -> second triplet at packet[1] bytes 9,10,11
            }
        };

        var packets = Rk84Protocol.BuildPersistentPerKeyReports(state);

        Assert.Equal(8, packets.Count);
        Assert.All(packets, p => Assert.Equal(65, p.Length));

        // Packet 0: standard mode = Custom (0x0E)
        Assert.Equal((byte)Rk84LightMode.Custom, packets[0][5]);

        // Packet 1..7 headers
        for (var i = 1; i <= 7; i++)
        {
            Assert.Equal(0x0A, packets[i][0]);
            Assert.Equal(0x07, packets[i][1]);
            Assert.Equal((byte)i, packets[i][2]);
        }

        // Persistent metadata in packet 1
        Assert.Equal(0x03, packets[1][3]);
        Assert.Equal(0x7E, packets[1][4]);
        Assert.Equal(0x01, packets[1][5]);

        // Esc RGB
        Assert.Equal(255, packets[1][6]);
        Assert.Equal(10, packets[1][7]);
        Assert.Equal(20, packets[1][8]);

        // Backtick RGB
        Assert.Equal(30, packets[1][9]);
        Assert.Equal(40, packets[1][10]);
        Assert.Equal(50, packets[1][11]);
    }

    [Fact]
    public void BuildTransientPerKeyReports_Produces7PacketsWithTransientHeader()
    {
        var colors = new Dictionary<int, RgbColor>
        {
            [0] = new RgbColor(100, 150, 200)
        };

        var packets = Rk84Protocol.BuildTransientPerKeyReports(colors, 0.5);

        Assert.Equal(7, packets.Count);
        Assert.Equal(0x06, packets[0][3]);
        Assert.Equal(0x00, packets[0][4]);
        // Esc starts at byte 5 in transient mode (scaled by 0.5)
        Assert.Equal(50, packets[0][5]);
        Assert.Equal(75, packets[0][6]);
        Assert.Equal(100, packets[0][7]);
    }

    [Fact]
    public void DynamicLightingMapper_MapsWindowsRegistrySnapshotToRk84()
    {
        var snapshot = new DynamicLightingSnapshot(
            HiveExists: true,
            AmbientLightingEnabled: true,
            BrightnessPercent: 80,
            SpeedRaw: 7,
            EffectType: WindowsDynamicEffectType.Breathing,
            UseSystemAccentColor: true,
            PrimaryColor: new RgbColor(255, 0, 0),
            SecondaryColor: RgbColor.Black,
            SystemAccentColor: new RgbColor(0, 120, 212),
            AppsUseLightTheme: false);

        var mapped = DynamicLightingMapper.MapToRk84State(snapshot, accentColorOnly: false);

        Assert.True(mapped.Enabled);
        Assert.Equal(Rk84LightMode.Breathing, mapped.Mode);
        Assert.Equal(4, mapped.Brightness);
        Assert.Equal(4, mapped.Speed);
        Assert.False(mapped.RainbowColors);
        Assert.Equal(new RgbColor(0, 120, 212), mapped.SolidColor);
    }

    [Fact]
    public void RgbColor_ParsesArgbAndAbgrCorrectly()
    {
        // HKCU\Software\Microsoft\Lighting Color = 4292114432 = 0xFFD47800 (ABGR -> Windows Blue #0078D4)
        var abgr = RgbColor.FromAbgr(4292114432u);
        Assert.Equal(new RgbColor(0x00, 0x78, 0xD4), abgr);

        // ARGB 0xFF123456 -> R=0x12, G=0x34, B=0x56
        var argb = RgbColor.FromArgb(0xFF123456u);
        Assert.Equal(new RgbColor(0x12, 0x34, 0x56), argb);
    }

    [Fact]
    public void LiveReadOnlyProbe_EnumeratesRkHidAndReadsWindowsSnapshot()
    {
        var hid = new Rk84HidService();
        var devices = hid.EnumerateDevices();
        _output.WriteLine($"Enumerated {devices.Count} VID_258A HID interface(s):");
        foreach (var d in devices)
        {
            _output.WriteLine(
                $"  {d.VidPidHex} [{d.CollectionTag}] Model='{d.ModelName}' Prod='{d.ProductString}' " +
                $"UP=0x{d.UsagePage:X4} U=0x{d.Usage:X4} Feat={d.FeatureReportByteLength} In={d.InputReportByteLength} Out={d.OutputReportByteLength} Control={d.IsControlInterface}");
        }

        var control = hid.FindActiveControlDevice();
        _output.WriteLine($"Selected control interface: {(control is null ? "NONE" : $"{control.VidPidHex} [{control.CollectionTag}] Feat={control.FeatureReportByteLength} Path={control.DevicePath}")}");

        var snapshot = DynamicLightingMapper.ReadCurrentSnapshot();
        _output.WriteLine($"Windows Snapshot: Hive={snapshot.HiveExists}, Enabled={snapshot.AmbientLightingEnabled}, Bright={snapshot.BrightnessPercent}%, Speed={snapshot.SpeedRaw}, Effect={snapshot.EffectType}, UseAccent={snapshot.UseSystemAccentColor}, Primary={snapshot.PrimaryColor.ToHex()}, Accent={snapshot.SystemAccentColor.ToHex()}, LightTheme={snapshot.AppsUseLightTheme}");
    }

    [Fact]
    public void NightScheduleEvaluator_HandlesOvernightAndDaytimeWindows()
    {
        // Overnight 22:00 -> 07:00
        Assert.True(NightScheduleEvaluator.IsWithinSchedule(new TimeSpan(23, 30, 0), 22, 7));
        Assert.True(NightScheduleEvaluator.IsWithinSchedule(new TimeSpan(2, 15, 0), 22, 7));
        Assert.False(NightScheduleEvaluator.IsWithinSchedule(new TimeSpan(7, 0, 0), 22, 7));
        Assert.False(NightScheduleEvaluator.IsWithinSchedule(new TimeSpan(14, 0, 0), 22, 7));

        // Same-day 09:00 -> 17:00
        Assert.True(NightScheduleEvaluator.IsWithinSchedule(new TimeSpan(12, 0, 0), 9, 17));
        Assert.False(NightScheduleEvaluator.IsWithinSchedule(new TimeSpan(20, 0, 0), 9, 17));
    }

    [Fact]
    public void AppStateStore_ExportsAndImportsProfileCleanly()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"rk84-test-{Guid.NewGuid():N}.json");
        try
        {
            var original = new SavedLightingProfile
            {
                Id = "orig-id",
                Name = "Test Export",
                Description = "Per-key WASD test",
                State = new Rk84LightingState
                {
                    Enabled = true,
                    Mode = Rk84LightMode.Custom,
                    Brightness = 4,
                    SolidColor = new RgbColor(10, 200, 255),
                    PerKeyColors = new Dictionary<int, RgbColor>
                    {
                        [14] = new RgbColor(255, 185, 0)
                    }
                }
            };

            AppStateStore.ExportProfileToFile(original, tempFile);
            var imported = AppStateStore.ImportProfileFromFile(tempFile);

            Assert.NotNull(imported);
            Assert.NotEqual(original.Id, imported!.Id);
            Assert.Equal("Test Export", imported.Name);
            Assert.Equal(Rk84LightMode.Custom, imported.State.Mode);
            Assert.Equal(new RgbColor(255, 185, 0), imported.State.PerKeyColors[14]);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void KeyBlockerDefaults_IncludeHomeEndPgUpPgDn()
    {
        var defaults = KeyBlockerService.DefaultBlockedVirtualKeys;
        Assert.Contains(KeyBlockerService.VK_HOME, defaults);
        Assert.Contains(KeyBlockerService.VK_END, defaults);
        Assert.Contains(KeyBlockerService.VK_PRIOR, defaults);
        Assert.Contains(KeyBlockerService.VK_NEXT, defaults);
        Assert.Equal(4, defaults.Length);
    }

    [Fact]
    public void IpcSerializer_RoundTripsCommandsAndEngineSnapshots()
    {
        var cmd = new IpcCommand
        {
            Type = IpcCommandType.ApplyManualState,
            LightingState = new Rk84LightingState
            {
                Enabled = true,
                Mode = Rk84LightMode.Breathing,
                Brightness = 4,
                Speed = 2,
                SolidColor = new RgbColor(12, 180, 240)
            }
        };

        var cmdJson = IpcSerializer.SerializeCommand(cmd);
        var cmdBack = IpcSerializer.DeserializeCommand(cmdJson);
        Assert.NotNull(cmdBack);
        Assert.Equal(IpcCommandType.ApplyManualState, cmdBack!.Type);
        Assert.Equal(Rk84LightMode.Breathing, cmdBack.LightingState!.Mode);
        Assert.Equal(new RgbColor(12, 180, 240), cmdBack.LightingState.SolidColor);

        var snap = new EngineSnapshot
        {
            ServiceProcessId = 4242,
            IsConnected = true,
            ConnectionTitle = "RK84N RGB",
            LastSendStatus = "Applied Breathing (1 pkt)",
            IsEnergySaverActive = true,
            IsCapsLockActive = true,
            LiveDeckColors = new Dictionary<int, RgbColor> { [2] = new RgbColor(255, 185, 0) }
        };

        var snapJson = IpcSerializer.SerializeSnapshot(snap);
        var snapBack = IpcSerializer.DeserializeSnapshot(snapJson);
        Assert.NotNull(snapBack);
        Assert.Equal(4242, snapBack!.ServiceProcessId);
        Assert.True(snapBack.IsConnected);
        Assert.True(snapBack.IsEnergySaverActive);
        Assert.True(snapBack.IsCapsLockActive);
        Assert.Equal(new RgbColor(255, 185, 0), snapBack.LiveDeckColors[2]);
    }

    [Fact]
    public void EnergySaverMonitor_Evaluates24H2ThreeStateAndLegacySignals()
    {
        // All off
        Assert.False(EnergySaverMonitor.EvaluateIsActive(energySaverStatus: 0, powerSavingStatus: 0, legacySystemStatusFlag: false));

        // Windows 11 24H2+ ENERGY_SAVER_STANDARD (1) and ENERGY_SAVER_HIGH_SAVINGS (2)
        // even when legacy APIs still report 0 / false
        Assert.True(EnergySaverMonitor.EvaluateIsActive(energySaverStatus: 1, powerSavingStatus: 0, legacySystemStatusFlag: false));
        Assert.True(EnergySaverMonitor.EvaluateIsActive(energySaverStatus: 2, powerSavingStatus: 0, legacySystemStatusFlag: false));

        // Windows 10 / 11 <=23H2 GUID_POWER_SAVING_STATUS fallback
        Assert.True(EnergySaverMonitor.EvaluateIsActive(energySaverStatus: 0, powerSavingStatus: 1, legacySystemStatusFlag: false));

        // Legacy GetSystemPowerStatus().SystemStatusFlag fallback
        Assert.True(EnergySaverMonitor.EvaluateIsActive(energySaverStatus: 0, powerSavingStatus: 0, legacySystemStatusFlag: true));
    }

    [Fact]
    public void EnergySaverMonitor_RegistersAndDisposesCleanly()
    {
        using var monitor = new EnergySaverMonitor();
        monitor.Start(initialWaitMs: 150);
        _output.WriteLine($"Live Energy Saver active: {monitor.IsEnergySaverActive}");
    }

    [Fact]
    public void AppPreferences_MigratesLegacyMicaFlagAndRoundTripsBackdropTypes()
    {
        var legacyOn = new AppPreferences { EnableMicaBackdrop = true, BackdropType = null };
        Assert.Equal(AppBackdropPreference.Mica, legacyOn.GetEffectiveBackdropPreference());

        var legacyOff = new AppPreferences { EnableMicaBackdrop = false, BackdropType = null };
        Assert.Equal(AppBackdropPreference.None, legacyOff.GetEffectiveBackdropPreference());

        var prefs = new AppPreferences();
        foreach (var mode in new[] { AppBackdropPreference.Mica, AppBackdropPreference.MicaAlt, AppBackdropPreference.Acrylic, AppBackdropPreference.None })
        {
            prefs.SetBackdropPreference(mode);
            Assert.Equal(mode, prefs.GetEffectiveBackdropPreference());
            Assert.Equal(mode != AppBackdropPreference.None, prefs.EnableMicaBackdrop);
        }
    }

    [Fact]
    public async Task IpcPipeTransport_TransfersCommandsAndSnapshotsAcrossPipe()
    {
        var pipeName = $"RK84Lighting_Test_{Guid.NewGuid():N}";
        using var server = new IpcPipeServer(pipeName);
        using var client = new IpcPipeClient(pipeName);

        var cmdReceived = new TaskCompletionSource<IpcCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
        var snapReceived = new TaskCompletionSource<EngineSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);

        server.CommandReceived += cmd =>
        {
            if (cmd.Type == IpcCommandType.SetQuickBrightness)
            {
                cmdReceived.TrySetResult(cmd);
                server.SendSnapshot(new EngineSnapshot
                {
                    ServiceProcessId = Environment.ProcessId,
                    IsConnected = true,
                    LastSendStatus = $"Brightness {cmd.IntValue * 20}%"
                });
            }
        };

        client.SnapshotReceived += snap =>
        {
            if (snap.LastSendStatus == "Brightness 60%")
                snapReceived.TrySetResult(snap);
        };

        var connectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ServiceConnectionChanged += ok => { if (ok) connectedTcs.TrySetResult(true); };

        server.Start();
        client.Start();

        Assert.True(await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        client.SendCommand(new IpcCommand { Type = IpcCommandType.SetQuickBrightness, IntValue = 3 });

        var receivedCmd = await cmdReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var receivedSnap = await snapReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, receivedCmd.IntValue);
        Assert.Equal("Brightness 60%", receivedSnap.LastSendStatus);
    }
}
