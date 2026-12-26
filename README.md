# RK84 Lighting

![Windows 11](https://img.shields.io/badge/Windows-11%20(x64)-0078D4?style=flat-square&logo=windows11)
![.NET 8](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?style=flat-square&logo=dotnet)
![Driverless HID](https://img.shields.io/badge/HID-User--Mode%20Only-10893E?style=flat-square)
![License](https://img.shields.io/badge/License-MIT-333333?style=flat-square)

A lightweight, native **Windows 11 Fluent / Mica** lighting utility for the **Royal Kludge RK84** mechanical keyboard. Built as a clean, fast replacement for the stock RK software—with real-time **Windows 11 Dynamic Lighting & Accent Color sync**, an interactive **84-key Per-Key Studio**, visual **Caps Lock / Scroll Lock key LED indicators**, and **smart desktop automations**—without installing any custom kernel drivers.

---

## Highlights

### Native Windows 11 Experience
- **True Windows 11 Mica & Fluent Design:** Matches Windows 11 Settings with automatic Light/Dark theme switching, native Windows accent integration, left-edge animated sidebar indicator pill, inertial smooth scrolling, and subtle page entrance transitions.
- **Native Dark/Light System Tray:** Minimize to tray to keep sync and automations running quietly in the background, with a native Fluent context menu for instant power, Windows Sync, and brightness control.
- **Live Home Dashboard:** Real-time 84-key rendered deck preview mirroring your active lighting mode, brightness, and live Caps Lock / Scroll Lock indicator states.

### Full RK84 Hardware Control
- **21 Built-In Hardware Effects:** Steady, Breathing, Custom Per-Key, Neon Stream, Sine Wave, Neon Cycle, Ambilight, Streamer, Stars Twinkle, Rainbow Roulette, Ripples Shining, and more—with 5-level brightness, 5-level speed, color picker, rainbow toggle, and onboard sleep timeout.
- **Interactive 84-Key Per-Key Studio:** Click or drag-paint across the exact RK84N 84-key ANSI matrix with Paint, Erase, Eyedropper, and one-click zone fills (All, WASD, Arrows, Function row, Modifiers).
- **Flash-Safe Live Preview + Onboard Persistence:** Live preview streams through the keyboard's transient `0x06` buffer while you paint; clicking **Save to keyboard** writes the persistent `0x03` 8-packet sequence to onboard memory so your layout stays active even after unplugging for **2.4GHz or Bluetooth** use.

### Driverless Windows 11 Dynamic Lighting Integration
Windows 11's built-in Dynamic Lighting Settings only lists hardware that implements USB-IF HID LampArray in firmware (or uses a WHQL-signed Virtual HID driver). Rather than requiring an unsigned driver, **RK84 Lighting** runs 100% in user mode:
- **Zero-CPU Registry & Accent Watcher:** Listens to `HKCU\Software\Microsoft\Lighting` (enable/disable, effect type, brightness, speed, primary color, system accent toggle) and Windows DWM Accent Color via `RegNotifyChangeKeyValue`, translating changes directly into RK84 HID Feature Reports.
- **Lock & Sleep Awareness:** Automatically turns LEDs **off (0%)** or lowers them to a **reduced brightness (20% / 40%)** on Windows Lock (`Win+L`), turns LEDs off on Sleep, and restores your lighting on Unlock/Wake.

### Smart Indicators & Automations
- **Toggleable Key Blocker (`Ctrl + Alt + F10`):** Block accidental presses on selected keys (defaults to `Home`, `End`, `PgUp`, and `PgDn` on the RK84's right column) with a single combo or from the tray menu—without affecting hardware `Fn + key` firmware shortcuts.
- **Caps Lock & Scroll Lock Visual LEDs:** Separate toggles and custom colors to light up a chosen RGB key (`Tab` for Caps Lock, `Pause` for Scroll Lock by default) whenever toggled on.
- **Per-App Auto-Profiles:** Automatically switch to a saved lighting profile when launching a chosen app or game (e.g. `cs2`, `Code`, `VALORANT-Win64-Shipping`) and restore cleanly when switching away.
- **Idle Auto-Dim:** Dim or turn off LEDs after configurable PC inactivity (`1–60` minutes) and wake instantaneously on input.
- **Night Schedule:** Lower maximum brightness or switch to a calm profile automatically during scheduled night hours.
- **Global Keyboard Shortcuts:** Native Win32 hotkeys (`Ctrl+Alt+F12` toggle LEDs, `Ctrl+Alt+PgUp/PgDn` brightness, `Ctrl+Alt+F11` cycle profiles).
- **Profile Backup & Sharing:** Export and import presets and custom 84-key layouts as portable `.json` files.

---

## Installation

### Option 1 — Windows Installer (Recommended, No CMD Required)
1. Download **`RK84Lighting-Setup-1.1.0.exe`** from the Releases page (or build it locally via `scripts/build-installer.ps1`).
2. Double-click the installer—it automatically matches Windows 11 Dark/Light mode and installs per-user into `%LocalAppData%\Programs\RK84Lighting` with **no administrator prompt required**.
3. Launch **RK84 Lighting** from the Start Menu or Desktop shortcut.

### Clean Zero-Residue Uninstall
Open **Windows Settings → Apps → Installed apps → RK84 Lighting → Uninstall**. The dark-mode uninstaller automatically:
- Closes any running instance of RK84 Lighting
- Removes Start Menu and Desktop shortcuts
- Removes startup and uninstall registry entries
- Deletes all user profiles, configuration, logs (`%AppData%\RK84Lighting`), and the installation directory—leaving **zero files or registry residue**.

---

## Supported Hardware & Connection Modes

| Model | USB VID:PID | Control Interface | Status |
| :--- | :---: | :---: | :--- |
| **RK84N RGB** | `258A:00C8` | `MI_01&COL05` (65-byte Feature Report `0x0A`) | Verified live |
| **RK84RGB N Wired** | `258A:010D` | 65-byte Feature Report `0x0A` | Supported |
| **RK84Pro N RGB** | `258A:00F3` | 65-byte Feature Report `0x0A` | Supported |
| **RK84 RGB ISO** | `258A:00F4` | 65-byte Feature Report `0x0A` | Supported |
| **RK84 RGB** | `258A:0059` | 65-byte Feature Report `0x0A` | Fallback |

> **Wired vs. 2.4GHz / Bluetooth:** Royal Kludge's proprietary configuration HID endpoint is exposed over **USB-C wired mode**. Bluetooth (and typically the 2.4GHz receiver) only forwards standard keystrokes. Any preset or per-key layout saved while connected over USB-C is stored in the keyboard's onboard memory and remains active when you unplug and switch to 2.4GHz or Bluetooth. You can inspect all connected `VID_258A` HID interfaces anytime under **Settings → HID device inspector & logs**.

---

## Building from Source

### Prerequisites
- Windows 10/11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`winget install Microsoft.DotNet.SDK.8`)
- *(Optional, to build the GUI installer)* [Inno Setup 6.6+](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`)

### Build & Run
```powershell
# Build Release
dotnet build RK84Lighting.sln -c Release

# Run Unit Tests
dotnet test RK84Lighting.sln -c Release

# Launch App
.\src\RK84Lighting.App\bin\Release\net8.0-windows\RK84Lighting.exe
```

### Build the Standalone Windows Installer
```powershell
# Default: compact single-file build (~4.4 MB installer, ~8.6 MB installed; auto-downloads .NET 8 Desktop Runtime if missing)
.\scripts\build-installer.ps1

# Optional: offline self-contained bundle (includes .NET 8 runtime inside the installer)
.\scripts\build-installer.ps1 -SelfContained
```

---

## Architecture

```text
rk84-software/
├── RK84Lighting.sln
├── installer/
│   └── RK84Lighting.iss              # Inno Setup 6.6+ dark/light installer & zero-residue uninstaller
├── scripts/
│   └── build-installer.ps1           # One-step test, win-x64 publish, and installer compiler
└── src/
    ├── RK84Lighting.Core/            # Pure C# HID protocol, 84-key map, Windows sync & automations
    │   ├── Automation/               # Lock key, idle time, foreground app, night schedule, hotkeys
    │   ├── Hid/                      # Win32 hid.dll P/Invoke, device discovery, 65-byte report builder
    │   ├── Layout/                   # Verified 84-key ANSI matrix coordinates & bIndex table
    │   ├── Models/                   # RgbColor, 21 hardware lighting modes, lighting state
    │   ├── Storage/                  # Local JSON state, profiles & .json export/import
    │   └── WindowsSync/              # HKCU\Software\Microsoft\Lighting & DWM accent watcher
    ├── RK84Lighting.App/             # Native Windows 11 WPF + WPF-UI Mica desktop application
    │   ├── Assets/app.ico            # Multi-resolution (16–256px) app & installer icon
    │   ├── Controls/                 # KeyboardCanvasControl & SmoothScrollBehavior
    │   ├── ViewModels/               # MainViewModel & KeyCapViewModel (CommunityToolkit.Mvvm)
    │   └── Views/                    # Home, Lighting, Per-Key Studio, Windows Sync, Automation, Profiles, Settings
    └── RK84Lighting.Tests/           # xUnit tests for HID reports, keymap, color math & automations
```

---

## Troubleshooting

- **Keyboard shows "Disconnected / Wireless":** Ensure the keyboard is plugged in via USB-C and its bottom power switch is set to Wired/Off (or wired data mode), then click the refresh button or check **Settings → HID device inspector & logs**.
- **Windows Dynamic Lighting changes aren't syncing:** Confirm **Windows Sync → Enable Windows Sync** is toggled on and check that **Windows Settings → Personalization → Dynamic Lighting → Use Dynamic Lighting on my devices** is enabled.
- **Caps Lock / Scroll Lock indicator disappears after unplugging:** Live key-lock indicators use the RK84's flash-safe transient buffer over USB-C so they never wear out onboard flash memory; normal saved lighting resumes seamlessly when unplugged.

---

## Credits & Protocol References

Protocol packet structures and RK84N (`0x258A:0x00C8`) key matrix indices were derived from the open-source Royal Kludge reverse-engineering community:
- [omeryagmurlu/rk84-rgb-control](https://github.com/omeryagmurlu/rk84-rgb-control) — RK84 HID report documentation and transient live buffer (`0x06`)
- [rnayabed/rangoli](https://github.com/rnayabed/rangoli) — Royal Kludge PID matrix configs (`c8.json`), hardware mode IDs, and Windows HID collection mapping

## License

MIT License.
