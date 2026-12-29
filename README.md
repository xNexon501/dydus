<p align="center">
  <img src="src/Dydus.App/Assets/dydus.svg" alt="DYDUŚ logo" width="128" height="128">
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
  <a href="https://www.virustotal.com/gui/file/ce3213d62c11acfd37390c93a458f0464bb0a17b8dff7a6986b6a2be05ce8740/detection"><img src="https://img.shields.io/badge/VirusTotal-0.10.0%20scan%20report-blue?logo=virustotal&logoColor=white" alt="VirusTotal scan report for the 0.10.0 installer"></a>
</p>

**DYDUŚ** (say *DIH-doosh*, [ˈdɨduɕ]) is my nickname. It also stands for Definitely Yours Driver Updater Software: a free, open-source driver updater that only uses trusted sources.

Updating your drivers matters. New ones fix bugs and security holes, and make your hardware work the way it should. Windows Update only covers part of that and often leaves devices on old drivers (the Realtek audio component below was from 2020). If you've never updated the drivers on your PC, or you just installed Windows, this is for you.

DYDUŚ asks Windows Update, the Microsoft Update Catalog, your PC maker and your graphics card maker for something newer, shows you what it found, and installs what you tick, all in one run. If a new driver misbehaves, one click brings the old one back.

It also does for NVIDIA **and AMD** cards what people use NVCleanstall for: a graphics driver without the maker's apps, with the parts you don't want left out or switched off. It's open source, and the driver keeps its original signature the whole time. [How that works](#a-clean-graphics-driver-nvidia-and-amd).

![DYDUŚ in the dark and the light theme. In front the check of a real PC: twelve updates, each with what the device is, who made the driver, and the installed and the new version with their dates](.github/readme/drivers.png)

## How to install

You need Windows 10 (1809 or newer) or Windows 11, 64-bit.

1. Download `Dydus-<version>-setup.exe` from the [latest release](https://github.com/xNexon501/dydus/releases/latest). Get it only from this repository.
2. If you want, [check the file](#checking-a-download) first.
3. Run it. Releases aren't code-signed yet, so Windows SmartScreen may warn about an unknown publisher. Click "More info", then "Run anyway".
4. Windows asks for administrator rights. DYDUŚ needs them to install drivers.
5. Open DYDUŚ from the Start menu and click "Scan my PC".

When there's a newer DYDUŚ, a scan says so in one line, and "About" has "Check for updates". Click "Update": DYDUŚ downloads the new version from GitHub, checks its SHA-256, installs it and opens again. It never updates itself without that click. (0.7.1 and older can't do this yet: run the new setup over them once, your settings and history stay.)

To remove it, go to Windows Settings, Apps, Installed apps, DYDUŚ, Uninstall. Restore points, driver backups and logs stay on the PC (the last two in `C:\ProgramData\Dydus`).

There's also a portable version, `Dydus-<version>-portable.exe`. It's a single file that runs without installing. Keep it in a folder of its own, not in Downloads: Windows also loads libraries that lie next to a program, and DYDUŚ runs as administrator. It can do everything except the background check and the command line, and Settings offers to install the full version. The [command line](#command-line) is a file of its own too.

## A clean graphics driver, NVIDIA and AMD

The normal graphics driver package brings a lot more than a driver: an app, an overlay, recording, telemetry, background services. DYDUŚ finds the newest driver for your card, downloads it from NVIDIA or AMD, and installs the display driver and the sound over HDMI and DisplayPort. That's it. The NVIDIA App, ShadowPlay, FrameView, AMD Software and AMD's User Experience Program are not installed. If you want AMD Software, you can [add it](#want-the-makers-app-after-all).

Under "Advanced options" on the Graphics card tab you decide about the rest:

| Option | NVIDIA | AMD |
|---|:---:|:---:|
| Install PhysX (only some older games need it) | Yes | - |
| Install AMD Software, without its telemetry and recording | - | Yes |
| Open the NVIDIA Control Panel's page in the Microsoft Store | Yes | - |
| Disable HDMI audio sleep, which cuts off the start of a sound after a moment of silence | Yes | Yes |
| Disable MPO overlays, for a screen that flickers or goes black | Yes | Yes |
| Disable Ansel | Yes | - |
| Show the DLSS indicator | Yes | - |
| Disable AMD Crash Defender | - | Yes |
| Disable controller emulation (a virtual gamepad for AMD Link) | - | Yes |
| Disable noise suppression | - | Yes |
| Disable the Bug Report Tool, AMD's window after a driver crash | - | Yes |

Nothing here changes until you tick it. The ticks show what your Windows has right now, also when another program changed it.

![DYDUŚ Graphics card tab: the open advanced options of an AMD Radeon RX 6800 XT, each with a short explanation](.github/readme/graphics-card.png)

### No driver reinstall needed

You can change these options on the driver you already have, even if something other than DYDUŚ installed it. Tick what you want, click "Apply", and only those things change. The driver itself stays as it is, and nothing is downloaded. The exception: to add AMD Software, or to bring back an AMD part that another program removed, DYDUŚ needs AMD's package (about 1 GB), and it asks you first. On my RX 6800 XT, taking out Crash Defender, controller emulation and noise suppression took 7 seconds.

- **The parts are really removed**, not just switched off: their driver package, device and service go away. Only PhysX has to be installed together with the driver.
- **You can go back.** DYDUŚ offers a restore point first, saves a copy of each AMD part before removing it, and gives every option except PhysX its own "Undo" in the History. PhysX is uninstalled when you untick it.
- **Your choice is remembered**, so the next driver update goes in the same way.

**The driver stays signed.** DYDUŚ never edits a driver file, so the signature from Microsoft and the maker stays valid. AMD ships parts like Crash Defender as separate signed packages, so DYDUŚ leaves the whole package out. The other options are settings written after a normal, signed install. Nothing gets re-signed with a homemade certificate, and there's no "unsigned driver" warning to click away.

### Want the maker's app after all?

Both are off until you ask for them, and the driver works without them.

- **AMD Software** (tuning, game settings): tick "Install AMD Software" and click "Apply", or install it together with a new driver. You get only the app from AMD's own signed package, plus Microsoft's Visual C++ library if your PC doesn't have it. No telemetry program, no recording, no VR add-on. The next driver update brings the matching version of the app and keeps your settings. Untick it to uninstall it. If you installed AMD Software with AMD's own installer, DYDUŚ leaves it alone.
- **NVIDIA Control Panel** (the classic one, not the NVIDIA App): NVIDIA took it out of its GeForce drivers with 610.47 and no longer develops it, but it is still in the Microsoft Store. The button opens its page there, and you install it with one click.

AMD's frame generation (AFMF) needs AMD Software. Whether it works without AMD's recording part, which DYDUŚ leaves out, is **untested**. If you try it, please [tell me](https://github.com/xNexon501/dydus/issues).

How that compares with the best-known tools for this:

| | DYDUŚ | NVCleanstall | TinyNvidiaUpdateChecker | Radeon Software Slimmer |
|---|---|---|---|---|
| NVIDIA cards | Yes | Yes | Yes | No |
| AMD cards | Yes | No | No | Yes |
| Finds and downloads the driver for you | Yes | Yes | Yes | No, you download AMD's installer yourself |
| Choose the parts of the driver | A short list, each with what it's for | Every component | Every component | Every component |
| Change them later | Any time, without a driver install, each with its own undo (except PhysX) | With a new driver install | With a new driver install | Yes, without a driver install |
| Driver signature | Always the original one | Some tweaks edit the driver, which then has to be signed again with a certificate made on your PC | The original one | The original one |
| Older driver versions | No | Yes | Yes | Yes, with any AMD installer you download |
| Updates your other drivers too | Yes | No | No | No |
| Open source | Yes, GPL-3.0 | No | Yes, GPL-3.0 | Yes, GPL-3.0 |

As far as I know, DYDUŚ is the first app that does all of this for both NVIDIA and AMD. If you know another one, tell me and I'll correct this.

NVCleanstall still does a few things DYDUŚ doesn't: it can install an older driver version, build an installer for another PC, and apply tweaks that need a modified driver, like adding unsupported cards. Those last ones are left out on purpose, because they would cost you the signature.

One honest note: I have an AMD card. The NVIDIA side was tried in a virtual machine, and disabling Ansel hasn't been tested on a real NVIDIA card yet. If you have one, I'd love to [hear how it went](https://github.com/xNexon501/dydus/issues).

## Why I made it

Driver updaters have a bad name, and most of them earned it. The popular ones pull drivers from their own databases, nag you about a Pro version, and happily swap a good driver for a worse one.

Before the first release I ran DYDUŚ, IObit Driver Booster and Snappy Driver Installer Origin side by side on a friend's PC. Driver Booster found two real updates that DYDUŚ missed (a driver from AMD's chipset package and a newer Realtek LAN driver), so DYDUŚ now checks both. It also wanted to replace Windows' built-in input device drivers with a third-party one. SDIO offered drivers from its packs, an older version of one driver, and a generic AHCI driver for the SATA controller Windows boots from.

I wanted something that does the useful part of that and none of the rest. DYDUŚ is that: official sources, the signature of every download checked, nothing installed you didn't tick, and a way back.

I'm one person, and DYDUŚ is still young. It has been running on my PC, that friend's PC, a freshly installed laptop and a test VM. If you hit something weird, please [open an issue](https://github.com/xNexon501/dydus/issues).

## Can I trust it?

Fair question, driver updaters don't have a great track record. Here's what's behind DYDUŚ:

- Drivers come only from the official sources listed below. Every download has to pass a signature check against the publisher it should come from before it gets anywhere near your system. A valid signature from someone else isn't enough.
- What was checked is what gets installed. Downloads, unpacked drivers and backups stay in folders that only administrators can change, so a program without administrator rights can't swap a file between the check and the install.
- No driver file is ever edited, so the maker's and Microsoft's signatures stay valid, and Windows checks them again at the install.
- There's a way back: a restore point, a copy of every driver that gets replaced, and an undo for the graphics options. Even an install cut off by a power failure keeps its entry in the History.
- Over 2,000 automated tests and CodeQL code scanning run on every commit.
- Driver installs are tried in a Hyper-V virtual machine first, then on real PCs.
- Every release is built by GitHub Actions straight from this repository, with SHA-256 sums, a build attestation and an SBOM, so you can [check](#checking-a-download) that what you downloaded matches the code.
- Every release is scanned on VirusTotal, and the link is in the release notes.
- It's GPL-3.0, so all of the code is right here to read.

## When to run it

Right now, if you've never done it, especially on an older PC. And right after a fresh Windows install, before you set up anything else: that's when the gap between what Windows Update put on and what the makers have published is usually the biggest.

After that, every few months, or whenever a device acts up or a new game wants a newer graphics driver. If you'd rather not remember, turn on the background check and DYDUŚ will tell you when there's something new.

## What it does

- Checks every device in one go, in about 10 to 25 seconds on the PCs I tried, and shows how many are done. Updates that are safe to install are ticked for you, anything else you can tick yourself.
- Shows for every driver what the device is, who made the driver, and both versions with their dates. A click opens the details, down to the hardware ID, and for Dell, HP, Lenovo and Intel drivers the maker's page about what changed.
- Tells you what an "Unknown device" probably is and who made it, as far as its IDs say, and looks it up in Microsoft's catalog when you click.
- Installs everything you ticked with one click and in one run, the graphics card too. Small drivers go in while the big ones still download, and you see how much, how fast and how long.
- Installs only what's missing, if you'd rather leave working drivers alone. And if you don't want to wait for it, it shuts the PC down when it's done.
- Finishes the job after a restart: click it in DYDUŚ, and the app opens once afterwards, installs what had to wait and shows you the result.
- Finds the newest NVIDIA, AMD or Intel graphics driver for your card and installs it silently. For NVIDIA you can choose Game Ready or Studio.
- Leaves out or switches off the parts of the NVIDIA or AMD driver you don't want, without touching its signature ([more](#a-clean-graphics-driver-nvidia-and-amd)).
- Keeps a history of every install, with who signed the driver. Rollback puts back the driver an update replaced.
- Keeps Windows Update away from your drivers, if you want: one switch in Settings (Windows' own setting, which Microsoft supports from Windows Pro up), or hide a single driver there. And it tells you when an older driver is back on a device it had updated.
- Fixes devices that report a problem (restart, reinstall, enable) and removes old driver packages no device uses any more.
- Saves the drivers you have before you reinstall Windows and puts them back afterwards, without internet too.
- Gets drivers onto a PC that has no internet yet, the graphics driver too, with a USB stick and a second PC.
- Saves a report of the last check as a text or CSV file, for example for a forum post.
- Can check in the background once in a while and show a notification. It's off until you turn it on, and it never installs anything by itself.
- Shows a log of every check and install, also while it runs, so you can see exactly what it does.
- Has a command line version, `dydus.exe`.
- Speaks English, Polish and Russian.

![DYDUŚ during a check: a ring with 25 of 99 devices checked, and under it the sources it asks](.github/readme/check.png)

![DYDUŚ installing ten drivers in one run, each with its state: installed, installing, waiting](.github/readme/run.png)

![DYDUŚ Tools tab: four tiles, devices with problems, PC without internet, driver backup and old driver packages](.github/readme/tools.png)

![DYDUŚ Logs tab: the log of a driver check, line by line](.github/readme/logs.png)

## Where drivers come from

| Source | What DYDUŚ takes from it |
|---|---|
| Windows Update | Drivers Microsoft offers for this PC |
| Microsoft Update Catalog | Microsoft-signed (WHQL) drivers for each device's hardware IDs |
| Dell, HP, Lenovo, ASUS | The PC maker's driver catalog for your model (ASUS: laptops) |
| Acer | The model's driver pack. Only Microsoft-signed drivers are installed from it, nothing in it is run |
| AMD | The chipset package on AMD desktops, Radeon graphics drivers |
| NVIDIA | Graphics drivers |
| Intel | Graphics, NPU, Wi-Fi and Bluetooth drivers from Intel's own list |

Nothing else. No driver packs, no mirrors, no "driver database" of my own. Realtek's LAN driver comes from Microsoft's catalog too. When realtek.com has a newer one than the catalog, DYDUŚ tells you and opens the page for you, but doesn't download it, because the downloads there sit behind a captcha. BIOS and firmware updates are never offered.

## What DYDUŚ won't do

- Offer a driver that doesn't match the device's hardware IDs, or one older than what you have. The one exception: when a sound, Bluetooth or network device, or a software part of its driver, runs on Windows' general driver, the maker's own one is offered even with a lower number. The two are numbered separately (Windows' 10.0, Realtek's 6.0), and the maker's was made for exactly that device.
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
| Backup and rollback | Restore point, backup of every replaced driver, one-click rollback | Device Manager's "Roll Back Driver" (one version back) | Restore point and rollback in the free version, driver backup in Pro | Restore point, driver backup |
| Open source | Yes, GPL-3.0 | No | No | Yes, GPL-3.0 |

Based on each product's own website and documentation, December 2026. If something here is out of date, open an issue and I'll fix it.

## Checking a download

To make sure a file is the one GitHub built from this repository:

```powershell
# Compare with the file's line in SHA256SUMS from the same release
Get-FileHash .\Dydus-0.10.1-setup.exe -Algorithm SHA256

# Or check GitHub's build attestation (needs the GitHub CLI)
gh attestation verify .\Dydus-0.10.1-setup.exe -R xNexon501/dydus
```

Every release also includes an SBOM (`.spdx.json`) that lists the components inside.

## FAQ

Click a question to open it.

<details>
<summary><b>Windows SmartScreen says "Windows protected your PC". Is it safe?</b></summary>

SmartScreen warns about any program that isn't code-signed or that few people have downloaded so far. DYDUŚ isn't code-signed yet. You can [check the file](#checking-a-download), then click "More info" and "Run anyway".

</details>

<details>
<summary><b>The first start takes several seconds and nothing shows. Why?</b></summary>

A freshly installed Windows 11 checks every new program online before it opens it, and it doesn't tell you. This part of Windows is called Smart App Control. It happens once, later starts take about half a second. If Smart App Control is fully turned on, Windows can block DYDUŚ completely, because it isn't code-signed yet.

</details>

<details>
<summary><b>My antivirus flags DYDUŚ. Why?</b></summary>

Driver updaters get flagged as "potentially unwanted" a lot, because so many of them come with ads and bundled software. On top of that, an unsigned program that asks for administrator rights and installs drivers looks suspicious to heuristics. Every release is built on GitHub from the code in this repository, and you can check it against `SHA256SUMS` and the build attestation. If your antivirus flags a release file, please open an issue with the antivirus name and the detection name, so I can report it as a false positive.

</details>

<details>
<summary><b>Do I still need Dell Command | Update, HP Support Assistant, Lenovo Vantage or MyASUS?</b></summary>

Not for drivers. DYDUŚ reads your PC maker's own driver catalog for your model (Dell, HP, Lenovo, ASUS laptops, and Acer's driver packs), and nothing of it keeps running after you close it. What it doesn't do is BIOS and firmware updates. For those, use your PC maker's support page.

</details>

<details>
<summary><b>Why didn't DYDUŚ find a driver for my device?</b></summary>

Most often the installed driver is already the newest one. DYDUŚ only offers a driver when an official source has one that matches the device and is newer (or takes the place of [Windows' general driver](#what-dyduś-wont-do)). Some makers don't publish their drivers to Windows Update or the Microsoft Update Catalog, and PC maker catalogs are only read for Dell, HP, Lenovo and Acer. "Show how it was checked" in the "..." menu of the results opens the check's log: which sources answered, which offers were skipped and why, and which devices weren't checked.

</details>

<details>
<summary><b>Is this an NVCleanstall alternative? Does it work for AMD?</b></summary>

Yes to both. You get the graphics driver without the maker's apps, plus options for the parts inside it, on NVIDIA and AMD cards. Unlike NVCleanstall, DYDUŚ is open source and never modifies the driver, so there is nothing to re-sign. [Here's the full comparison](#a-clean-graphics-driver-nvidia-and-amd), including what NVCleanstall can do and DYDUŚ can't.

</details>

<details>
<summary><b>Will disabling these things give me more FPS?</b></summary>

Don't count on it. What you get is fewer services and devices in the background, and a fix for annoyances like cut-off HDMI sound. Anyone promising you big FPS gains from this is guessing.

</details>

<details>
<summary><b>Does DYDUŚ send anything about me?</b></summary>

No. See [Privacy](#privacy).

</details>

## Privacy

DYDUŚ has no telemetry and no account, and it doesn't collect anything about you. It goes online only when you start a check or an install, or when the background check you turned on runs. Then it talks only to the sources listed above and to GitHub, to see if there's a newer DYDUŚ. To find drivers it has to send those sources your devices' hardware IDs and your PC model, the same as any driver search. Logs and crash reports never leave your PC.

## Command line

The installer puts the CLI in `C:\Program Files\Dydus\cli\dydus.exe`. For a USB stick or a script there's `Dydus-<version>-cli.exe` in the release: one file, nothing to install. Keep it in a folder of its own, like the portable version.

<details>
<summary><b>All commands</b></summary>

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

</details>

<details>
<summary><b>Exit codes, for scripts</b></summary>

| Code | Meaning |
|---:|---|
| 0 | Done, or nothing to do |
| 1 | Wrong option, or the named device has nothing to install |
| 2 | Could not start, e.g. a file can't be read or another DYDUŚ is changing drivers |
| 3 | Something failed or could not be checked; the output says what |
| 4 | Needs an administrator terminal |
| 130 | Cancelled |
| 3010 | Done, restart Windows to finish |

Add `--yes` to run without questions, and `--json` to `update` for a result a script can read.

</details>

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

[GPL-3.0-or-later](LICENSE). The libraries DYDUŚ uses and their licenses: [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
