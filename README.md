<div align="center">
  <img src="assets/logo.png" alt="RK84 Lighting logo" width="96" height="96" />
  <h1>RK84 Lighting</h1>
  <p>
    A lightweight, native <strong>Windows 11 Fluent / Mica</strong> lighting and utility app for the <strong>Royal Kludge RK84</strong> mechanical keyboard — with real-time Windows 11 Dynamic Lighting &amp; Accent sync, an 84-key Per-Key Studio, toggleable Key Blocker, and ultra-low-power standby.
  </p>

  <p>
    <a href="https://github.com/Cedrickylo/rk84-win-app/releases/latest">
      <img src="https://img.shields.io/github/v/release/Cedrickylo/rk84-win-app?style=flat-square&amp;label=Release&amp;color=0078D4" alt="Latest Release" />
    </a>
    <img src="https://img.shields.io/badge/Windows-11%20%2F%2010%20(x64)-0078D4?style=flat-square&amp;logo=windows11&amp;logoColor=white" alt="Windows 11 x64" />
    <img src="https://img.shields.io/badge/.NET-11.0%20WPF-512BD4?style=flat-square&amp;logo=dotnet&amp;logoColor=white" alt=".NET 11 WPF" />
    <img src="https://img.shields.io/badge/HID-Driverless%20User--Mode-10893E?style=flat-square" alt="Driverless HID" />
    <a href="LICENSE">
      <img src="https://img.shields.io/github/license/Cedrickylo/rk84-win-app?style=flat-square&amp;color=333333" alt="MIT License" />
    </a>
  </p>

  <p>
    <a href="#features">Features</a> •
    <a href="#installation">Installation</a> •
    <a href="#supported-hardware">Supported Hardware</a> •
    <a href="#building-from-source">Build from Source</a> •
    <a href="#troubleshooting">Troubleshooting</a>
  </p>
</div>

---

## Features

### Native Windows 11 Interface & Tray
- **True Windows 11 Mica & Fluent Design:** Follows your Windows 11 Light/Dark theme and accent color automatically, with a native left-edge animated sidebar pill, inertial smooth scrolling, and subtle page entrance transitions.
- **Native Win32 Dark/Light System Tray:** Genuine Windows 11 dark-mode right-click menu anchored directly to the tray icon with native cascading submenus and dynamic connected/disconnected icon badges.
- **Live Home Dashboard:** Real-time 84-key deck preview reflecting your current mode, brightness, Caps/Scroll Lock indicators, and Key Blocker status.
- **Ultra-Lightweight Footprint:** ~4 MB installer, ~6.8 MB single-file installed footprint, ~6–11 MB tray RAM, and automatic **Windows 11 EcoQoS (Efficiency Mode)** standby with zero timer wakeups whenever the keyboard is unplugged.
- **Built-In Background Auto-Updater:** Quietly checks stable GitHub Releases on your chosen schedule (or manually in **Settings → App updates**, or turned off entirely), skips cleanly when offline, displays formatted release notes with native Windows 11 notifications, and auto-updates with SHA-256 verification and zero UAC prompts.

### Full RK84 Hardware Control
- **21 Built-In Hardware Effects:** Steady, Breathing, Custom Per-Key, Neon Stream, Sine Wave, Neon Cycle, Ambilight, Streamer, Stars Twinkle, Rainbow Roulette, Ripples Shining, and more—with 5-level brightness, 5-level speed, color picker, rainbow toggle, and onboard sleep timeout.
- **Interactive 84-Key Per-Key Studio:** Click or drag-paint across the exact RK84N 84-key ANSI layout with Paint, Erase, Eyedropper, and one-click zone fills (`All`, `WASD`, `Arrows`, `Function row`, `Modifiers`).
- **Flash-Safe Live Preview + Onboard Memory Save:** Live preview uses the keyboard's transient `0x06` buffer while painting; clicking **Save to keyboard** writes the persistent 8-packet `0x03` layout so it remains active unplugged on **2.4GHz and Bluetooth**.

### Driverless Windows 11 Dynamic Lighting Sync
- **Zero-Driver Integration:** Watches `HKCU\Software\Microsoft\Lighting` (Windows Dynamic Lighting) and Windows DWM System Accent Color using zero-CPU Win32 registry notifications (`RegNotifyChangeKeyValue`) and updates the RK84 directly over standard user-mode USB HID (`hid.dll`).
- **Lock & Sleep Awareness:** Automatically dims to **0% (Off)**, **20% (Dim)**, or **40% (Low)** when Windows locks (`Win+L`), turns off on Sleep, and restores lighting on Unlock/Wake.

### Smart Indicators & Automations
- **Toggleable Key Blocker (`Ctrl + Alt + F10`):** Block accidental presses on selected keys (`Home`, `End`, `PgUp`, and `PgDn` by default, customizable to include `Del`, `PrtSc`, `Pause`, `Insert`, `Win`, `Caps`) without affecting hardware `Fn + key` firmware shortcuts. Works across Wired, 2.4GHz, and Bluetooth.
- **Zero-Flicker Caps Lock & Scroll Lock Indicators:** Independent toggles and custom colors to light up a chosen RGB key (`Tab` for Caps Lock, `Pause` for Scroll Lock by default) with continuous double-buffered framing on Steady/Custom modes.
- **Per-App Auto-Profiles:** Automatically switch to a saved lighting profile when launching a chosen app or game (e.g., `Code`, `cs2`, `VALORANT-Win64-Shipping`) and restore when switching away.
- **Idle Auto-Dim & Night Schedule:** Lower brightness after configurable PC inactivity (`1–60` min) or during scheduled night hours.
- **Global Shortcuts & Profile Sharing:** Native Win32 hotkeys (`Ctrl+Alt+F12` toggle LEDs, `Ctrl+Alt+PgUp/PgDn` brightness, `Ctrl+Alt+F11` cycle profiles, `Ctrl+Alt+F10` key blocker) and `.json` profile export/import.

---

## Installation

### Recommended: Windows Installer (No Command Line Required)
1. Download an installer from [**GitHub Releases**](https://github.com/Cedrickylo/rk84-win-app/releases/latest):
   - **Online / Compact (`RK84Lighting-Setup-<version>.exe`, ~4 MB):** Downloads and installs Microsoft `.NET 11 Desktop Runtime (x64)` automatically if it isn't already installed.
   - **Offline (`RK84Lighting-Setup-<version>-offline.exe`, ~60 MB):** Bundles the Microsoft `.NET 11 Desktop Runtime (x64)` prerequisite directly inside the installer so you can install completely offline with zero internet access.
2. Double-click the installer—it automatically matches Windows 11 Dark/Light mode and installs per-user into `%LocalAppData%\Programs\RK84Lighting` with **no UAC admin prompt** (UAC is only requested if `.NET 11 Desktop Runtime` needs to be installed).

### Clean Zero-Residue Uninstall
Uninstall anytime from **Windows Settings → Apps → Installed apps → RK84 Lighting → Uninstall**. The dark-mode uninstaller closes running instances and removes all shortcuts, startup/uninstall registry entries, `%AppData%\RK84Lighting`, and the installation folder—leaving **zero residue**.

---

## Supported Hardware

| Model | USB VID:PID | Control Interface | Status |
| :--- | :---: | :---: | :--- |
| **RK84N RGB** | `258A:00C8` | `MI_01&COL05` (65-byte Feature Report `0x0A`) | Verified live |
| **RK84RGB N Wired** | `258A:010D` | 65-byte Feature Report `0x0A` | Supported |
| **RK84Pro N RGB** | `258A:00F3` | 65-byte Feature Report `0x0A` | Supported |
| **RK84 RGB ISO** | `258A:00F4` | 65-byte Feature Report `0x0A` | Supported |
| **RK84 RGB** | `258A:0059` | 65-byte Feature Report `0x0A` | Fallback |

> [!NOTE]
> **Wired vs. 2.4GHz / Bluetooth:** Royal Kludge exposes the proprietary HID lighting configuration endpoint over **USB-C wired mode**. Any hardware preset or per-key layout saved while connected over USB-C is stored in onboard memory and remains active when unplugged on 2.4GHz or Bluetooth. When unplugged, **RK84 Lighting** switches its tray icon to an offline badge and enters **Windows 11 EcoQoS standby** while keeping the `Ctrl + Alt + F10` Key Blocker active.

> [!TIP]
> On the RK84N, the physical **Caps Lock** key's own LED is hardwired in firmware as a white-only status indicator. In **Automation → Caps Lock LED indicator**, you can assign any other RGB key (defaults to `Tab`) to display your chosen custom color when Caps Lock is active.

---

## Building from Source

### Prerequisites
- Windows 10 or Windows 11 (x64)
- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) (`winget install Microsoft.DotNet.SDK.11`)
- *(Optional, for building the installer)* [Inno Setup 6.6+](https://jrsoftware.org/isinfo.php) (`winget install JRSoftware.InnoSetup`)

### Build, Test & Run
```powershell
# Clone the repository
git clone https://github.com/Cedrickylo/rk84-win-app.git
cd rk84-win-app

# Build Release & run unit tests
dotnet build RK84Lighting.sln -c Release
dotnet test RK84Lighting.sln -c Release

# Launch the app
.\src\RK84Lighting.App\bin\Release\net11.0-windows\RK84Lighting.exe
```

### Build the Windows Installer
```powershell
# Compact online installer (~4 MB; auto-fetches .NET 11 Desktop Runtime if missing)
.\scripts\build-installer.ps1

# Offline installer (~60 MB; bundles .NET 11 Desktop Runtime prerequisite inside the installer)
.\scripts\build-installer.ps1 -Offline

# Build both online and offline installers together (used by GitHub Releases CI)
.\scripts\build-installer.ps1 -All

# Optional: override version explicitly (defaults to <Version> in Directory.Build.props)
.\scripts\build-installer.ps1 -Version 1.3.0 -All
```

### Automated GitHub Releases
GitHub Releases are automated via [`.github/workflows/release.yml`](.github/workflows/release.yml):
- **Automatic on `v*` tag push:** Pushing a semantic version tag (e.g. `v1.3.0` or `v1.4.0-rc.1`) — directly to GitHub or mirrored via Bitbucket Pipelines — automatically stamps `<Version>` into `Directory.Build.props` in CI (without committing back to `main`), runs unit tests, compiles both the compact online installer (`RK84Lighting-Setup-<version>.exe`) and the offline prerequisite-bundled installer (`RK84Lighting-Setup-<version>-offline.exe`), packages a portable `.zip`, generates `SHA256SUMS.txt`, uses curated notes from `CHANGELOG.md` (or auto-generates them from Git commits via `scripts/generate-changelog.ps1` if no matching section exists), and publishes the GitHub Release.
- **Manual dispatch:** You can also trigger the **Release** workflow manually from the GitHub Actions tab with an optional tag, draft, or pre-release flag.

---

## Project Structure

```text
.
├── RK84Lighting.sln
├── assets/
│   └── logo.png                      # App logo for README and documentation
├── installer/
│   └── RK84Lighting.iss              # Inno Setup 6.6+ dark/light installer & zero-residue uninstaller
├── scripts/
│   └── build-installer.ps1           # Automated test, publish, and installer build pipeline
└── src/
    ├── RK84Lighting.Core/            # User-mode HID protocol, 84-key map, Windows sync & automations
    ├── RK84Lighting.App/             # Native Windows 11 WPF + WPF-UI Mica desktop app & Win32 tray
    └── RK84Lighting.Tests/           # xUnit tests for HID reports, keymap, color math & automations
```

---

## Troubleshooting

<details>
<summary><strong>Keyboard shows "Not connected (Standby)" while plugged in</strong></summary>

1. Verify your RK84 is connected directly via USB-C and its bottom power switch is set to **Wired / Off** mode (not BT/2.4G).
2. Open **Settings → HID device inspector & logs → Rescan** to see every detected `VID_258A` interface.
3. If your RK84 revision uses a different PID, please open a [Hardware / Feature Request](https://github.com/Cedrickylo/rk84-win-app/issues/new/choose) with the VID:PID shown in the inspector.
</details>

<details>
<summary><strong>Windows Dynamic Lighting changes are not syncing</strong></summary>

1. Open **Windows Sync** in the app and confirm **Enable Windows Sync** is toggled on.
2. Click **Windows Settings** and verify **Use Dynamic Lighting on my devices** is enabled in Windows 11.
</details>

<details>
<summary><strong>Why does the app use ~120–180 MB RAM while the window is open?</strong></summary>

Hardware-accelerated WPF + Windows 11 Mica rendering allocates GPU/DWM composition surfaces while the UI window is open (similar to Windows 11 Settings itself). As soon as you close the window to the system tray, the visual tree is unmounted and working-set memory drops to **~6–12 MB**.
</details>

---

## Contributing & Community

Contributions, bug reports, and new RK84 PID mappings are welcome! Please read:
- [Contributing Guide](CONTRIBUTING.md)
- [Code of Conduct](CODE_OF_CONDUCT.md)
- [Security Policy](SECURITY.md)
- [Changelog](CHANGELOG.md)

## Credits

RK84 HID report structures and `0x258A:0x00C8` matrix indices were built upon research from the open-source Royal Kludge community:
- [omeryagmurlu/rk84-rgb-control](https://github.com/omeryagmurlu/rk84-rgb-control)
- [rnayabed/rangoli](https://github.com/rnayabed/rangoli)

## License

Licensed under the [MIT License](LICENSE).
