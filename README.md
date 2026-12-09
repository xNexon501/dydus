# DYDUŚ

[![CI](https://github.com/xNexon501/dydus/actions/workflows/ci.yml/badge.svg)](https://github.com/xNexon501/dydus/actions/workflows/ci.yml)
[![Latest release](https://img.shields.io/github/v/release/xNexon501/dydus)](https://github.com/xNexon501/dydus/releases/latest)
[![License: GPL-3.0-or-later](https://img.shields.io/badge/license-GPL--3.0--or--later-blue)](LICENSE)

**Definitely Yours Driver Updater Software.** An open-source driver updater for Windows 10 and 11. No ads, no tracking, no bundled extras.

DYDUŚ reads your hardware the way Device Manager does, looks for newer drivers only at official sources (Windows Update, the Microsoft Update Catalog, your PC maker and your graphics card maker), checks every download's signature, and installs drivers through the standard Windows Plug and Play mechanism. Before it changes anything, it makes a restore point and backs up the driver it replaces.

![The Drivers tab after a check](.github/readme/drivers.png)

## Features

- **Drivers:** one click checks every device; safe updates are ticked for you, the others you can tick yourself; "Update selected" downloads, verifies and installs them.
- **Graphics card:** the newest driver from NVIDIA, AMD or Intel for your card, installed silently, with the vendor's release channels (for example NVIDIA Game Ready or Studio).
- **History and rollback:** every install is listed, and one click puts back the driver an update replaced.
- **Tools:** fix devices that report a problem (restart, reinstall, enable), and remove old driver packages no device uses from the driver store.
- **Background check (optional, off by default):** a scheduled check that only shows a notification. It never installs anything by itself.
- **Command line:** everything above is also available as `dydus.exe` (see below).
- English and Polish.

![The Graphics card tab](.github/readme/graphics-card.png)

![The Tools tab: old driver packages](.github/readme/tools.png)

## Where drivers come from

| Source | What |
|---|---|
| Windows Update | Drivers Microsoft offers for this PC |
| Microsoft Update Catalog | Microsoft-signed (WHQL) drivers for each device's hardware IDs |
| Dell, HP, Lenovo | The PC maker's driver catalog for your model |
| Acer | The model's driver pack (only drivers signed by Microsoft are installed from it, nothing in it is run) |
| AMD | The chipset package on AMD desktops; Radeon graphics drivers |
| NVIDIA | Graphics drivers |
| Intel | Graphics drivers from the Microsoft Update Catalog |

No third-party driver packs, mirrors or "driver databases". When realtek.com lists a newer LAN driver than the one installed, DYDUŚ only tells you and lets you copy the link: its downloads sit behind a captcha, so DYDUŚ does not download from it.

## Safety rules

- A driver is offered only when it matches the device's hardware IDs. Never an older version than the one installed.
- A driver from your PC maker is not replaced by a generic one by default.
- Storage controllers (the disk your Windows runs from) are never updated automatically, only when you choose them.
- Every download: HTTPS only, from the source's own hosts, Authenticode signature with the expected publisher, SHA-256 when the source provides it. The driver's INF is checked again right before installing.
- A restore point before installing, and a backup of every driver that gets replaced.

## Download

Get it from the [Releases page](https://github.com/xNexon501/dydus/releases/latest). Windows 10 (1809 or newer) or Windows 11, 64-bit.

- **`Dydus-<version>-setup.exe`** (recommended): installs into Program Files with a Start menu shortcut. Only this form has the optional background check.
- **`Dydus-<version>-portable.exe`**: one file, runs without installing. Its first start takes a few seconds longer (it unpacks itself). Everything except the background check; Settings offers to install the full version.

DYDUŚ asks for administrator rights at start: installing drivers needs them.

**Releases are not code-signed yet**, so Windows SmartScreen may warn about an unknown publisher ("More info", then "Run anyway"). Before you run a file, you can check it:

```powershell
# Compare with the file's line in SHA256SUMS from the same release
Get-FileHash .\Dydus-0.1.0-setup.exe -Algorithm SHA256

# Or check that GitHub built it from this repository (GitHub CLI)
gh attestation verify .\Dydus-0.1.0-setup.exe -R xNexon501/dydus
```

Each release also has an SBOM (`.spdx.json`) listing the components inside.

## Privacy

DYDUŚ collects nothing and sends nothing about you. There is no telemetry and no account. It connects to the network only when you start a check or an install, or when you turned on the background check, and then only to the sources above and to GitHub (for its own update check). To find drivers it sends those sources what any driver search needs: your devices' hardware IDs and your PC model. Logs and crash reports stay on your PC.

## Command line

The installed version puts the CLI in `C:\Program Files\Dydus\cli\dydus.exe`.

```text
dydus scan                  list devices like Device Manager does
dydus check                 look for newer drivers (read-only)
dydus update                check, show the plan, ask, then install (administrator terminal)
dydus gpu [update]          the graphics card's newest driver
dydus history / rollback    past installs and putting back a replaced driver
dydus fix                   devices that report a problem, and fixes for them
dydus cleanup [--remove]    old driver packages no device uses
dydus background on|off     the optional background check
```

`dydus --help` lists every option.

## Building

Requirements: Windows 10/11 (x64) and the .NET 10 SDK.

```powershell
dotnet build Dydus.slnx
dotnet test --solution Dydus.slnx
dotnet run --project src/Dydus.Cli -- --version
```

## Contributing

Bug reports and pull requests are welcome, see [CONTRIBUTING.md](.github/CONTRIBUTING.md). Security problems: please report them privately, see [SECURITY.md](.github/SECURITY.md).

## License

[GPL-3.0-or-later](LICENSE).
