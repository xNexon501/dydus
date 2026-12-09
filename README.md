<p align="center">
  <img src="src/Dydus.App/Assets/dydus.svg" alt="DYDUŚ logo" width="96" height="96">
</p>

<h1 align="center">DYDUŚ</h1>

<p align="center">
  <b>Definitely Yours Driver Updater Software</b><br>
  A free, open-source driver updater for Windows 10 and 11 that only uses official sources.
</p>

<p align="center">
  <a href="https://github.com/xNexon501/dydus/releases/latest"><b>Download the latest release</b></a>
</p>

<p align="center">
  <a href="https://github.com/xNexon501/dydus/actions/workflows/ci.yml"><img src="https://github.com/xNexon501/dydus/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/xNexon501/dydus/releases/latest"><img src="https://img.shields.io/github/v/release/xNexon501/dydus" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0--or--later-blue" alt="License: GPL-3.0-or-later"></a>
</p>

DYDUŚ lists your devices the way Device Manager does and asks Windows Update, the Microsoft Update Catalog, your PC maker and your graphics card maker whether they have something newer. You see what it found and where it came from, and you pick what gets installed. Before anything changes, it makes a restore point and backs up the driver it replaces, so one click in History puts the old one back.

![DYDUŚ Drivers tab after a check: driver updates from the Microsoft Update Catalog with installed and new versions](.github/readme/drivers.png)

## Why I made it

Driver updaters have a bad name, and most of them earned it. The popular ones pull drivers from their own databases, nag you about a Pro version, and happily replace a driver that works fine.

Before the first release I ran DYDUŚ, IObit Driver Booster and Snappy Driver Installer Origin side by side on a friend's PC. Driver Booster found two real updates that DYDUŚ missed (a driver from AMD's chipset package and a newer Realtek LAN driver), so DYDUŚ now checks both. It also wanted to replace Windows' built-in input device drivers with a third-party one. SDIO offered drivers from its packs, an older version of one driver, and a generic AHCI driver for the SATA controller Windows boots from.

I wanted something that does the useful part of that and none of the rest. DYDUŚ is that: official sources, the signature of every download checked, nothing installed you didn't tick, and a way back.

This is the first release and I'm one person. It was tested on my PC, that friend's PC and a Hyper-V virtual machine, so expect rough edges and please [report them](https://github.com/xNexon501/dydus/issues).

## What it does

- Checks every device in one go. Updates that are safe to install are ticked for you, anything else you can tick yourself.
- Finds the newest NVIDIA, AMD or Intel graphics driver for your card and installs it silently. For NVIDIA you can choose Game Ready or Studio.
- Keeps a history of every install. Rollback puts back the driver an update replaced.
- Fixes devices that report a problem (restart, reinstall, enable) and removes old driver packages no device uses any more.
- Can check in the background once in a while and show a notification. It's off until you turn it on, and it never installs anything by itself.
- Shows a log of every check and install, so you can see exactly what it did.
- Has a command line version, `dydus.exe`.
- Speaks English and Polish.

![DYDUŚ Graphics card tab: the AMD Radeon driver with its release channel](.github/readme/graphics-card.png)

![DYDUŚ Tools tab: devices with problems and old driver packages in the driver store](.github/readme/tools.png)

![DYDUŚ Logs tab: the log of a graphics card check with every request it made](.github/readme/logs.png)

## Where drivers come from

| Source | What DYDUŚ takes from it |
|---|---|
| Windows Update | Drivers Microsoft offers for this PC |
| Microsoft Update Catalog | Microsoft-signed (WHQL) drivers for each device's hardware IDs |
| Dell, HP, Lenovo | The PC maker's driver catalog for your model |
| Acer | The model's driver pack. Only Microsoft-signed drivers are installed from it, nothing in it is run |
| AMD | The chipset package on AMD desktops, Radeon graphics drivers |
| NVIDIA | Graphics drivers |
| Intel | Graphics drivers from the Microsoft Update Catalog |

Nothing else. No driver packs, no mirrors, no "driver database" of my own. Realtek is a special case: when realtek.com has a newer LAN driver than yours, DYDUŚ tells you and gives you the link, but doesn't download it, because the downloads there sit behind a captcha. BIOS and firmware updates are never offered.

## What DYDUŚ won't do

- Offer a driver that doesn't match the device's hardware IDs, or one older than what you have.
- Swap a driver from your PC maker for a generic one, unless you tick it.
- Update the controller of the disk Windows runs from, unless you choose to.
- Install anything that isn't downloaded over HTTPS from the source's own servers and signed by the publisher it should be. When the source publishes a SHA-256 hash, that has to match too. The driver's INF file is checked once more right before the install.
- Start a scan when you open it. Nothing happens until you click.
- Send anything about you anywhere (more under [Privacy](#privacy)).

## How it compares

| | DYDUŚ | Windows Update | IObit Driver Booster | Snappy Driver Installer Origin |
|---|---|---|---|---|
| Where drivers come from | Windows Update, Microsoft Update Catalog, your PC maker, your graphics card maker | Drivers hardware makers publish through Microsoft | IObit's own driver database | Driver packs collected by the project |
| Third-party driver packs | No | No | Its own database | Yes |
| Ads, upsell, bundled offers | None | None | Pro upgrade offers and sale pop-ups | None |
| Price | Free | Free, part of Windows | Free version, paid Pro subscription | Free |
| Backup and rollback | Restore point, backup of every replaced driver, one-click rollback | Device Manager's "Roll Back Driver" (one version back) | Rollback in the free version, driver backup in Pro | Restore point, driver backup |
| Open source | Yes, GPL-3.0 | No | No | Yes, GPL-3.0 |

Based on each product's own website and documentation, December 2026. If something here is out of date, open an issue and I'll fix it.

## When you don't need DYDUŚ

Honestly, most of the time. Windows Update already installs the drivers Microsoft thinks are right for your PC, and a newer driver rarely makes a working device faster. It can just as well bring new bugs. If everything works, leaving it alone is fine.

It's worth updating when a device doesn't work or shows a problem in Device Manager, when a newer driver fixes a bug you actually have, when a new game wants a newer graphics driver, or when there's a security fix. That's when DYDUŚ is useful.

If your PC maker's own tool works for you (Dell Command | Update, HP Support Assistant, Lenovo Vantage), keep using it. Those also update the BIOS and firmware, which DYDUŚ doesn't touch. On a work PC, use whatever your IT department gives you.

## How to install

You need Windows 10 (1809 or newer) or Windows 11, 64-bit.

1. Download `Dydus-<version>-setup.exe` from the [latest release](https://github.com/xNexon501/dydus/releases/latest). Get it only from this repository.
2. If you want, check the file first (see below).
3. Run it. Releases aren't code-signed yet, so Windows SmartScreen may warn about an unknown publisher. Click "More info", then "Run anyway".
4. Windows asks for administrator rights. DYDUŚ needs them to install drivers.
5. Open DYDUŚ from the Start menu and click "Scan my PC".

To remove it, go to Windows Settings, Apps, Installed apps, DYDUŚ, Uninstall. Restore points, driver backups and logs stay on the PC (the last two in `C:\ProgramData\Dydus`).

There's also a portable version, `Dydus-<version>-portable.exe`. It's a single file that runs without installing. The first start takes a few seconds longer because it unpacks itself. It can do everything except the background check, and Settings offers to install the full version.

### Checking a download

To make sure a file is the one GitHub built from this repository:

```powershell
# Compare with the file's line in SHA256SUMS from the same release
Get-FileHash .\Dydus-0.1.0-setup.exe -Algorithm SHA256

# Or check GitHub's build attestation (needs the GitHub CLI)
gh attestation verify .\Dydus-0.1.0-setup.exe -R xNexon501/dydus
```

Every release also includes an SBOM (`.spdx.json`) that lists the components inside.

## FAQ

**Windows SmartScreen says "Windows protected your PC". Is it safe?**

SmartScreen warns about any program that isn't code-signed or that few people have downloaded so far. DYDUŚ isn't code-signed yet. You can [check the file](#checking-a-download), then click "More info" and "Run anyway".

**My antivirus flags DYDUŚ. Why?**

Driver updaters get flagged as "potentially unwanted" a lot, because so many of them come with ads and bundled software. On top of that, an unsigned program that asks for administrator rights and installs drivers looks suspicious to heuristics. Every release is built on GitHub from the code in this repository, and you can check it against `SHA256SUMS` and the build attestation. If your antivirus flags a release file, please open an issue with the antivirus name and the detection name, so I can report it as a false positive.

**Do I need to update drivers at all?**

Often not. See [When you don't need DYDUŚ](#when-you-dont-need-dyduś).

**Why didn't DYDUŚ find a driver for my device?**

Most often the installed driver is already the newest one. DYDUŚ only offers a driver when an official source has one that matches the device and is newer. Some makers don't publish their drivers to Windows Update or the Microsoft Update Catalog, and PC maker catalogs are only read for Dell, HP, Lenovo and Acer. "Check details" on the results screen opens the check's log: which sources answered, which offers were skipped and why, and which devices weren't checked.

**Does DYDUŚ send anything about me?**

No. See [Privacy](#privacy).

## Privacy

DYDUŚ has no telemetry and no account, and it doesn't collect anything about you. It goes online only when you start a check or an install, or when the background check you turned on runs. Then it talks only to the sources listed above and to GitHub, to see if there's a newer DYDUŚ. To find drivers it has to send those sources your devices' hardware IDs and your PC model, the same as any driver search. Logs and crash reports never leave your PC.

## Command line

The installer puts the CLI in `C:\Program Files\Dydus\cli\dydus.exe`.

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

You need Windows 10/11 (x64) and the .NET 10 SDK.

```powershell
dotnet build Dydus.slnx
dotnet test --solution Dydus.slnx
dotnet run --project src/Dydus.Cli -- --version
```

## Contributing

Bug reports and pull requests are welcome, see [CONTRIBUTING.md](.github/CONTRIBUTING.md). If you found a security problem, please report it privately, see [SECURITY.md](.github/SECURITY.md).

## License

[GPL-3.0-or-later](LICENSE).
