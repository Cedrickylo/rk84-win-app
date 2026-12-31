# Changelog

All notable changes to **RK84 Lighting** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.3.0] - 2026-12-31

### Added
- **Background GitHub Release Update Checker:** Automatically checks stable releases on `Cedrickylo/rk84-win-app` asynchronously in the headless background service with zero UI or tray blocking, ETag conditional caching, and pre-flight offline detection that skips silently without errors when disconnected.
- **Configurable Update Schedule in Settings → App updates:** Toggle automatic background checks on or off completely, pick preset intervals (`1`, `3`, `7`, `14`, `30` days) or enter a custom day interval (`1–365`), and trigger an on-demand **Check now** anytime.
- **Native Windows 11 Update Notifications & In-App Banner:** Shows a Windows 11 notification when a new release is detected in the tray (clicking it opens the update dialog directly), adds an `"Update available"` entry to the tray context menu, and displays a dismissible Fluent update banner + Settings indicator dot inside the app.
- **Built-In Release Notes & One-Click Auto-Updater:** Native Fluent update dialog displaying formatted Markdown changelog notes, live streaming download progress, mandatory SHA-256 verification against `SHA256SUMS.txt`, and automatic zero-UAC `/SILENT` updating (supporting both Inno Setup installs and portable builds).

### Changed
- Updated the Windows 11 Inno Setup installer (`RK84Lighting.iss`) to support automatic silent relaunch (`/LAUNCHAFTERUPDATE`) after an in-app auto-update completes.

## [1.2.0] - 2026-12-26

### Changed
- Migrated all projects (`RK84Lighting.Core`, `RK84Lighting.App`, `RK84Lighting.Tests`) from end-of-support .NET 8 to **.NET 11** (`net11.0-windows`).
- Upgraded `Microsoft.Win32.SystemEvents` (`11.0.1`), `WPF-UI` (`4.3.0`), and `CommunityToolkit.Mvvm` (`8.4.2`).
- Replaced reflection-based JSON serialization with compile-time `System.Text.Json` source generation (`AppStateJsonContext`).
- Replaced `object` monitors with `.NET` native `System.Threading.Lock` in `Rk84HidService` and `KeyBlockerService`.
- Enabled `.NET 11` WPF weak-event memory improvements (`Switch.System.Windows.EnableWeakEventMemoryImprovements`) and `TieredPGO`.
- Updated the dark-mode installer (`RK84Lighting-Setup-1.2.0.exe`) to check and auto-install the `.NET 11 Desktop Runtime (x64)` if missing.

## [1.1.0] - 2026-12-26

### Added
- Native Windows 11 Fluent / Mica desktop application (`RK84Lighting.App`) targeting Royal Kludge RK84 RGB keyboards (`VID 0x258A`, verified live on `PID 0x00C8` RK84N RGB).
- **Home** dashboard with live 84-key rendered deck preview, quick lighting/brightness controls, Caps/Scroll Lock badges, and quick profile launcher.
- **21 built-in RK84 hardware effects** with 5-level brightness, 5-level speed, solid color picker, Windows Accent shortcut, rainbow cycle toggle, and onboard sleep timeout.
- **Per-Key Studio** with click-and-drag 84-key painting, Paint/Erase/Eyedropper tools, zone fills (`All`, `WASD`, `Arrows`, `Function row`, `Modifiers`), flash-safe live preview (`0x06`), and onboard memory save (`0x03`).
- **Driverless Windows 11 Dynamic Lighting & Accent Sync** via event-driven Win32 registry notifications (`HKCU\Software\Microsoft\Lighting` & DWM Accent), plus Lock (Off / 20% / 40%) and Sleep LED control.
- **Toggleable Key Blocker (`Ctrl + Alt + F10`)** defaulting to `Home`, `End`, `PgUp`, and `PgDn` while preserving hardware `Fn + key` combos.
- **Zero-flicker Caps Lock & Scroll Lock visual LED indicators** with independent toggles, customizable colors, and selectable indicator keys.
- **Automations:** Idle auto-dim, Night schedule, Per-app auto-profiles, Global keyboard shortcuts, and `.json` profile export/import.
- **Native Win32 Dark/Light System Tray** with connected/disconnected icon badges, status header, and instant HID plug/unplug wake notifications.
- **Ultra-low-power standby mode** using Windows 11 EcoQoS (Efficiency Mode) and zero timer wakeups while disconnected.
- **Dark/Light GUI Installer & Zero-Residue Uninstaller** (`Inno Setup 6.6+`, compact ~4 MB single-file distribution with automatic `.NET 8 Desktop Runtime` check).
