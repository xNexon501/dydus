# Security policy

DYDUŚ runs as administrator and installs drivers, so security reports are very welcome.

## Supported versions

Only the latest release gets fixes. Please check that the problem is still there in the latest release (or in `main`) before reporting it.

## Reporting a vulnerability

Please report it privately through GitHub: **[Report a vulnerability](https://github.com/xNexon501/dydus/security/advisories/new)** (the "Security" tab of this repository). Do not open a public issue for a security problem.

Useful details: the DYDUŚ version, the Windows version, what an attacker needs (for example a standard user account on the same PC, a network position, a malicious download), the steps to reproduce, and what happens.

DYDUŚ is maintained by one person, so answers come on a best-effort basis, as soon as possible. Once a fix is released, the advisory is published with credit to you, unless you prefer otherwise.

## What matters most

- **The elevation boundary.** Anything a standard user (or malware running as that user) can change that the elevated app or CLI then reads, runs or writes through: files in the user's profile, scheduled tasks, named objects, the folder the portable app unpacks into.
- **Download verification.** A way to make DYDUŚ install or run a file that is not the vendor's original: HTTPS, host allowlists, Authenticode signer checks, SHA-256 checks, archive extraction.
- **Driver installation.** A way to make DYDUŚ install a driver that does not match the device, an older driver over a newer one, or a generic driver over the PC maker's one against its rules.
- **The release files.** Problems with the installer, the portable exe, or the release workflow.

Out of scope: problems that need administrator rights already (an administrator can install any driver anyway), and bugs in the drivers that vendors publish.
