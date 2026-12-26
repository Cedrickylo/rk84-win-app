# Security Policy

## Architecture & Safety Model

**RK84 Lighting** runs exclusively in **Windows user mode**:
- Communicates with Royal Kludge keyboards through standard Win32 `hid.dll` (`HidD_SetFeature`) calls—no custom or unsigned kernel drivers are installed.
- Installs per-user into `%LocalAppData%\Programs\RK84Lighting` without requiring administrator privileges.
- Does not transmit telemetry, analytics, or network requests (the installer only downloads Microsoft's official `.NET 11 Desktop Runtime` from `aka.ms` if it is not already installed on the system).

## Supported Versions

| Version | Supported |
| :--- | :---: |
| `1.2.x` (.NET 11) | Yes |
| `< 1.2.0` | No |

## Reporting a Vulnerability

If you discover a security issue (such as unsafe deserialization, installer privilege escalation, or unintended HID writes), please **do not** open a public issue with exploit details. Instead, use GitHub's private vulnerability reporting on [Cedrickylo/rk84-win-app/security/advisories](https://github.com/Cedrickylo/rk84-win-app/security/advisories) or contact the maintainer directly. Please include:
- A clear description of the issue and affected files/version
- Steps to reproduce
- Any suggested fix or mitigation
