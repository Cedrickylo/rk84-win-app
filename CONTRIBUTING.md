# Contributing to RK84 Lighting

Thank you for your interest in contributing to **RK84 Lighting**!

## Development Setup

1. Install Windows 10/11 (x64) and the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).
2. Clone the repository:
   ```powershell
   git clone https://github.com/Cedrickylo/rk84-win-app.git
   cd rk84-win-app
   ```
3. Build and run unit tests:
   ```powershell
   dotnet build RK84Lighting.sln -c Release
   dotnet test RK84Lighting.sln -c Release
   ```

## Adding Support for Another RK84 Revision / PID

1. Plug in your keyboard via USB-C and open **Settings → HID device inspector & logs → Rescan**.
2. Note the **VID:PID** (e.g. `258A:00C8`), **Collection** (e.g. `COL05`), and **Feature Report length** (`Feat=65B`).
3. Add the PID entry to `Rk84HidService.KnownRk84Pids` in `src/RK84Lighting.Core/Hid/Rk84Device.cs` (and verify the key matrix `bIndex` values in `src/RK84Lighting.Core/Layout/Rk84KeyMap.cs` if your layout differs).
4. Add or update unit tests in `src/RK84Lighting.Tests/Rk84ProtocolTests.cs`.

## Pull Request Guidelines

- Keep `dotnet build RK84Lighting.sln -c Release` at **0 warnings and 0 errors**.
- Ensure `dotnet test RK84Lighting.sln -c Release` passes completely.
- Keep all HID operations strictly **user-mode** (no unsigned kernel drivers) and respect Windows 11 Fluent spacing, text wrapping, and dark/light theme support.
- Focus each PR on one clear feature or bug fix.
