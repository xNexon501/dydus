<p align="center">
  <img src="src/Dydus.App/Assets/dydus.svg" alt="" width="96" height="96">
</p>

<h1 align="center">DYDUŚ</h1>

<p align="center">
  <b>Definitely Yours Driver Updater Software.</b><br>
  An open-source driver updater for Windows 10 and 11. No ads, no tracking, no bundled extras.
</p>

<p align="center">
  <a href="https://github.com/xNexon501/dydus/actions/workflows/ci.yml"><img src="https://github.com/xNexon501/dydus/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/xNexon501/dydus/releases/latest"><img src="https://img.shields.io/github/v/release/xNexon501/dydus" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0--or--later-blue" alt="License: GPL-3.0-or-later"></a>
</p>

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

No third-party driver packs, mirrors or "driver databases". When realtek.com lists a newer LAN driver than the one installed, DYDUŚ only tells you and lets you copy the link: its downloads sit behind a captcha, so DYDUŚ does not download from it. BIOS and firmware updates are never offered.

## How DYDUŚ compares

| | DYDUŚ | Windows Update | IObit Driver Booster | Snappy Driver Installer Origin |
|---|---|---|---|---|
| Where drivers come from | Windows Update, Microsoft Update Catalog, your PC maker, your graphics card maker | Drivers hardware makers publish through Microsoft | IObit's own driver database | Driver packs collected by the project |
| Third-party driver packs | No | No | Its own database | Yes |
| Ads, upsell, bundled offers | None | None | Pro upgrade offers and sale pop-ups | None |
| Price | Free | Free, part of Windows | Free version, paid Pro subscription | Free |
| Backup and rollback | Restore point, backup of every replaced driver, one-click rollback | Device Manager's "Roll Back Driver" (one version back) | Rollback in the free version, driver backup in Pro | Restore point, driver backup |
| Open source | Yes, GPL-3.0 | No | No | Yes, GPL-3.0 |

Compiled from each product's own website and documentation, December 2026. Something out of date? Please open an issue.

## When you don't need DYDUŚ

Most PCs don't need a driver updater. Windows Update already installs the drivers Microsoft considers right for your PC, and a newer driver rarely makes a working device faster: it can just as well bring new bugs. If everything works, leaving it alone is a fine choice.

A driver update is worth it when a device doesn't work or reports a problem in Device Manager, when a newer driver fixes a bug you actually have, when a new game needs a newer graphics driver, or when a driver gets a security fix. DYDUŚ is made for those moments: it shows what is newer and where it comes from, and you decide what gets installed.

If your PC maker's own tool works for you (Dell Command | Update, HP Support Assistant, Lenovo Vantage), keep using it: it also updates the BIOS and firmware, which DYDUŚ never touches. On a PC managed by your employer's IT, use what they provide.

## Safety rules

- A driver is offered only when it matches the device's hardware IDs. Never an older version than the one installed.
- A driver from your PC maker is not replaced by a generic one by default.
- Storage controllers (the disk your Windows runs from) are never updated automatically, only when you choose them.
- Every download: HTTPS only, from the source's own hosts, Authenticode signature with the expected publisher, SHA-256 when the source provides it. The driver's INF is checked again right before installing.
- A restore point before installing, and a backup of every driver that gets replaced.

## How to install

Requirements: Windows 10 (1809 or newer) or Windows 11, 64-bit.

1. Open the [latest release](https://github.com/xNexon501/dydus/releases/latest) and download **`Dydus-<version>-setup.exe`**. Download DYDUŚ only from this repository.
2. Optional: check the file (see below).
3. Run it. Windows SmartScreen may warn about an unknown publisher, because releases are not code-signed yet: click "More info", then "Run anyway".
4. Windows asks for administrator rights: DYDUŚ needs them to install drivers.
5. Start DYDUŚ from the Start menu and click "Scan my PC". The scan starts only when you click, and nothing is installed until you choose it.

To remove it: Windows Settings, Apps, Installed apps, DYDUŚ, Uninstall. Restore points, driver backups and logs it made stay on the PC.

**Portable version:** `Dydus-<version>-portable.exe` is one file that runs without installing. Its first start takes a few seconds longer (it unpacks itself). It has everything except the optional background check; Settings offers to install the full version.

### Checking a download

Before you run a file, you can check that it is the one GitHub built from this repository:

```powershell
# Compare with the file's line in SHA256SUMS from the same release
Get-FileHash .\Dydus-0.1.0-setup.exe -Algorithm SHA256

# Or check that GitHub built it from this repository (GitHub CLI)
gh attestation verify .\Dydus-0.1.0-setup.exe -R xNexon501/dydus
```

Each release also has an SBOM (`.spdx.json`) listing the components inside.

## FAQ

**Windows SmartScreen says "Windows protected your PC". Is it safe?**

SmartScreen warns about every program that isn't code-signed or that few people have downloaded yet. DYDUŚ releases are not code-signed yet. Check the file as shown in [Checking a download](#checking-a-download), then click "More info" and "Run anyway".

**My antivirus flags DYDUŚ. Why?**

Driver updaters are often flagged as "potentially unwanted" because many of them come with ads and bundled software, and an unsigned program that asks for administrator rights and installs drivers looks suspicious to heuristics. DYDUŚ is built on GitHub from the source code in this repository, and each release can be checked against its `SHA256SUMS` and GitHub's build attestation. If your antivirus flags a release file, please open an issue with the antivirus name and the detection name, so it can be reported as a false positive.

**Do I need to update drivers at all?**

Often not, see [When you don't need DYDUŚ](#when-you-dont-need-dyduś).

**Why didn't DYDUŚ find a driver for my device?**

DYDUŚ offers a driver only when an official source has one that matches the device's hardware IDs and is newer than the installed one. Often the installed driver is simply the newest. Some makers don't publish their drivers to Windows Update or the Microsoft Update Catalog, and PC maker catalogs are read only for Dell, HP, Lenovo and Acer. "Check details" on the results screen shows the check's log: which sources answered, which offers were skipped and why, and which devices were not checked.

**Does DYDUŚ send anything about me?**

No. No telemetry, no account, no ads. It sends the driver sources only what a driver search needs, see [Privacy](#privacy).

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
