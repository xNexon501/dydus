<p align="center">
  <img src="src/Dydus.App/Assets/dydus.svg" alt="DYDUŚ logo" width="96" height="96">
</p>

<h1 align="center">DYDUŚ</h1>

<p align="center">
  <b>Definitely Yours Driver Updater Software</b><br>
  A FOSS Driver Updater for Windows 10 and 11. Official sources only, officially yours.
</p>

<p align="center">
  <a href="https://github.com/xNexon501/dydus/releases/latest"><b>Download the latest release</b></a>
</p>

<p align="center">
  <a href="https://github.com/xNexon501/dydus/actions/workflows/ci.yml"><img src="https://github.com/xNexon501/dydus/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/xNexon501/dydus/releases/latest"><img src="https://img.shields.io/github/v/release/xNexon501/dydus" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-GPL--3.0--or--later-blue" alt="License: GPL-3.0-or-later"></a>
  <a href="https://www.virustotal.com/gui/file/2573af661ce33935b07f09f946636cdcdd18418ac3dcf029a720968b3e5a806d/detection"><img src="https://img.shields.io/badge/VirusTotal-0.6.0%20scan%20report-blue?logo=virustotal&logoColor=white" alt="VirusTotal scan report for the 0.6.0 installer"></a>
</p>

**DYDUŚ** (say *DIH-doosh*, [ˈdɨduɕ]) is my nickname. It also stands for Definitely Yours Driver Updater Software: a free, open-source driver updater that only uses trusted sources.

Updating your drivers matters. New ones fix bugs and security holes, and make your hardware work the way it should. Windows Update only covers part of that and often leaves devices on old drivers (the Realtek audio component below was from 2020). If you've never updated the drivers on your PC, or you just installed Windows, this is for you.

DYDUŚ asks Windows Update, the Microsoft Update Catalog, your PC maker and your graphics card maker for something newer, shows you what it found, and installs what you tick. If a new driver misbehaves, one click brings the old one back.

![DYDUŚ Drivers tab after a check: driver updates from the Microsoft Update Catalog with installed and new versions](.github/readme/drivers.png)

## How to install

You need Windows 10 (1809 or newer) or Windows 11, 64-bit.

1. Download `Dydus-<version>-setup.exe` from the [latest release](https://github.com/xNexon501/dydus/releases/latest). Get it only from this repository.
2. If you want, [check the file](#checking-a-download) first.
3. Run it. Releases aren't code-signed yet, so Windows SmartScreen may warn about an unknown publisher. Click "More info", then "Run anyway".
4. Windows asks for administrator rights. DYDUŚ needs them to install drivers.
5. Open DYDUŚ from the Start menu and click "Scan my PC".

To remove it, go to Windows Settings, Apps, Installed apps, DYDUŚ, Uninstall. Restore points, driver backups and logs stay on the PC (the last two in `C:\ProgramData\Dydus`).

There's also a portable version, `Dydus-<version>-portable.exe`. It's a single file that runs without installing. The first start takes a few seconds longer because it unpacks itself. It can do everything except the background check, and Settings offers to install the full version.

## Why I made it

Driver updaters have a bad name, and most of them earned it. The popular ones pull drivers from their own databases, nag you about a Pro version, and happily swap a good driver for a worse one.

Before the first release I ran DYDUŚ, IObit Driver Booster and Snappy Driver Installer Origin side by side on a friend's PC. Driver Booster found two real updates that DYDUŚ missed (a driver from AMD's chipset package and a newer Realtek LAN driver), so DYDUŚ now checks both. It also wanted to replace Windows' built-in input device drivers with a third-party one. SDIO offered drivers from its packs, an older version of one driver, and a generic AHCI driver for the SATA controller Windows boots from.

I wanted something that does the useful part of that and none of the rest. DYDUŚ is that: official sources, the signature of every download checked, nothing installed you didn't tick, and a way back.

I'm one person, and DYDUŚ is still young. It has been running on my PC, that friend's PC and a test VM. If you hit something weird, please [open an issue](https://github.com/xNexon501/dydus/issues).

## Can I trust it?

Fair question, driver updaters don't have a great track record. Here's what's behind DYDUŚ:

- Drivers come only from the official sources listed below. Every download has to pass a signature check against the publisher it should come from before it gets anywhere near your system.
- Over 1,900 automated tests and CodeQL code scanning run on every commit.
- Driver installs are tried in a Hyper-V virtual machine first, then on real PCs.
- Every release is built by GitHub Actions straight from this repository, with SHA-256 sums, a build attestation and an SBOM, so you can [check](#checking-a-download) that what you downloaded matches the code.
- Every release is scanned on VirusTotal, and the link is in the release notes.
- It's GPL-3.0, so all of the code is right here to read.

## When to run it

Right now, if you've never done it, especially on an older PC. And right after a fresh Windows install, before you set up anything else: that's when the gap between what Windows Update put on and what the makers have published is usually the biggest.

After that, every few months, or whenever a device acts up or a new game wants a newer graphics driver. If you'd rather not remember, turn on the background check and DYDUŚ will tell you when there's something new.

## What it does

- Checks every device in one go. Updates that are safe to install are ticked for you, anything else you can tick yourself.
- Finds the newest NVIDIA, AMD or Intel graphics driver for your card and installs it silently. For NVIDIA you can choose Game Ready or Studio.
- Keeps a history of every install. Rollback puts back the driver an update replaced.
- Fixes devices that report a problem (restart, reinstall, enable) and removes old driver packages no device uses any more.
- Saves the drivers you have before you reinstall Windows and puts them back afterwards, without internet too.
- Gets drivers onto a PC that has no internet yet, with a USB stick and a second PC.
- Saves a report of the last check as a text or CSV file, for example for a forum post.
- Can check in the background once in a while and show a notification. It's off until you turn it on, and it never installs anything by itself.
- Shows a log of every check and install, so you can see exactly what it did.
- Has a command line version, `dydus.exe`.
- Speaks English and Polish.

![DYDUŚ Graphics card tab: an AMD Radeon card with its driver version, up to date](.github/readme/graphics-card.png)

![DYDUŚ Tools tab: four tiles, devices with problems, PC without internet, driver backup and old driver packages](.github/readme/tools.png)

![DYDUŚ Logs tab: the log of a driver check, line by line](.github/readme/logs.png)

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

Nothing else. No driver packs, no mirrors, no "driver database" of my own. Realtek is a special case: when realtek.com has a newer LAN driver than yours, DYDUŚ tells you and opens the page for you, but doesn't download it, because the downloads there sit behind a captcha. BIOS and firmware updates are never offered.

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

## Checking a download

To make sure a file is the one GitHub built from this repository:

```powershell
# Compare with the file's line in SHA256SUMS from the same release
Get-FileHash .\Dydus-0.6.0-setup.exe -Algorithm SHA256

# Or check GitHub's build attestation (needs the GitHub CLI)
gh attestation verify .\Dydus-0.6.0-setup.exe -R xNexon501/dydus
```

Every release also includes an SBOM (`.spdx.json`) that lists the components inside.

## FAQ

**Windows SmartScreen says "Windows protected your PC". Is it safe?**

SmartScreen warns about any program that isn't code-signed or that few people have downloaded so far. DYDUŚ isn't code-signed yet. You can [check the file](#checking-a-download), then click "More info" and "Run anyway".

**My antivirus flags DYDUŚ. Why?**

Driver updaters get flagged as "potentially unwanted" a lot, because so many of them come with ads and bundled software. On top of that, an unsigned program that asks for administrator rights and installs drivers looks suspicious to heuristics. Every release is built on GitHub from the code in this repository, and you can check it against `SHA256SUMS` and the build attestation. If your antivirus flags a release file, please open an issue with the antivirus name and the detection name, so I can report it as a false positive.

**Do I still need Dell Command | Update, HP Support Assistant or Lenovo Vantage?**

Not for drivers. DYDUŚ reads your PC maker's own driver catalog for your model (Dell, HP, Lenovo, and Acer's driver packs), and nothing of it keeps running after you close it. What it doesn't do is BIOS and firmware updates. For those, use your PC maker's support page.

**Why didn't DYDUŚ find a driver for my device?**

Most often the installed driver is already the newest one. DYDUŚ only offers a driver when an official source has one that matches the device and is newer. Some makers don't publish their drivers to Windows Update or the Microsoft Update Catalog, and PC maker catalogs are only read for Dell, HP, Lenovo and Acer. "Check details" in the "..." menu of the results opens the check's log: which sources answered, which offers were skipped and why, and which devices weren't checked.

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
dydus backup save|restore   the PC's drivers in a folder, for a Windows reinstall
dydus offline save|download|install
                            drivers for a PC without internet
dydus report                check and save a report as a text or CSV file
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
