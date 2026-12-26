# Changelog

All notable changes to **RK84 Lighting** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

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
