# Contributing to DYDUŚ

Thanks for your interest. Bug reports, hardware reports and pull requests are welcome.

## Before you start

- **Bugs:** open an issue with the "Bug report" form. Paste the system information (About page, "Copy") and the log of the failing check or install.
- **New features, new driver sources, new dependencies:** open an issue first and wait for a "yes" before writing code. DYDUŚ is deliberately small, and some ideas conflict with the rules below.
- **Security problems:** never in a public issue, see [SECURITY.md](SECURITY.md).

## Rules every change follows

These are what make DYDUŚ different from other driver updaters. A pull request that breaks one of them will not be merged.

- **Official sources only.** Windows Update, the Microsoft Update Catalog, and the hardware or PC makers' own servers. No third-party driver packs or mirrors. Every source has a host allowlist and an expected signer.
- **Every download is checked:** HTTPS only, Authenticode signature with the expected publisher (`WinVerifyTrust`), SHA-256 when the source provides it, and the driver's INF is checked again before installing.
- **Correct matching:** a driver is offered only when it matches the device's hardware IDs. Never an older version (the maker's sound, Bluetooth or network driver in the place of Windows' general one is not one: the two are numbered separately), never a generic driver over the PC maker's one by default, and storage controllers are never updated automatically.
- **Windows mechanisms:** devices are read through SetupAPI/CfgMgr32 (never WMI), drivers are installed through Plug and Play (never forced onto a device).
- **No shell command lines.** Prefer Windows APIs. When a process is unavoidable, use `ProcessStartInfo.ArgumentList`, never a string-built command line or a shell.
- **Untrusted input has limits:** size limits and timeouts on network and parsing code, XML with DTD processing off.
- **Respect for the user:** no telemetry, no ads, no background service, no autostart. A scan starts only after the user clicks.

## Building and testing

Requirements: Windows 10/11 (x64) and the .NET 10 SDK.

```powershell
dotnet build Dydus.slnx
dotnet test --solution Dydus.slnx
dotnet format Dydus.slnx --verify-no-changes
dotnet run --project src/Dydus.Cli -- --version
```

- `src/Dydus.Core`: pure logic (INF parsing, matching, ranking, policies). Tests are required for every change here.
- `src/Dydus.Windows`: Windows API calls (SetupAPI, CfgMgr32, WinVerifyTrust, Plug and Play install, System Restore).
- `src/Dydus.Sources`: driver sources. Their parsers are tested on recorded answers in `tests/fixtures`.
- `src/Dydus.Engine`: the check, update and rollback steps shared by the app and the CLI.
- `src/Dydus.Cli`, `src/Dydus.App` (WinUI 3), `src/Dydus.Notifier` (background check notifications).

Tests never use the network and never install drivers. Driver installs are tested by hand in a virtual machine first, not on a real PC.

## Pull requests

- One logical change per pull request, with tests where the code is testable.
- The build has no warnings (warnings are errors), tests pass, and `dotnet format --verify-no-changes` is clean.
- Commit messages: a conventional prefix and an English description, for example `fix: skip phantom devices in scan`.
- Comments explain *why* when the reason is not obvious (a Windows quirk, a security reason).
- Text the user sees uses a plain hyphen `-`, not an em dash. App texts come in English, Polish and Russian (`src/Dydus.App/Strings`).

## License

DYDUŚ is licensed under [GPL-3.0-or-later](../LICENSE). By sending a pull request you agree that your contribution is licensed under the same terms.
