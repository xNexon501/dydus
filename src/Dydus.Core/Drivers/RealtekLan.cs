using System.Globalization;
using Dydus.Core.Hardware;

namespace Dydus.Core.Drivers;

/// <summary>Realtek's two Windows driver lines for its PCIe Ethernet controllers.</summary>
public enum RealtekLanFamily
{
    /// <summary>The NDIS driver (Windows 10 and 11). Package <c>10.NN.x</c>, INF <c>DriverVer</c> <c>10.NN.x.x</c>.</summary>
    Ndis,

    /// <summary>
    /// The NetAdapterCx driver (Windows 11 only). Package <c>11.0NN.x</c>, INF <c>DriverVer</c> <c>11xx.NN.x.x</c>, where the first
    /// number names the chips it is for: 1168 and 1166 (1 Gb/s), 1125 (2.5), 1126 (5), 1110 (10).
    /// </summary>
    NetAdapterCx,
}

/// <summary>A driver package Realtek lists on its download page.</summary>
/// <param name="PackageVersion">As the page shows it, e.g. <c>10.80.50</c>.</param>
/// <param name="Line">The number that tells releases of one family apart (80 in <c>10.80.50</c>, 31 in <c>11.031.50</c>).</param>
/// <param name="PowerSaving">False for the "Not Support Power Saving" build of the release (<c>10.80.20</c>, <c>11.031.20</c>).</param>
public sealed record RealtekLanRelease(RealtekLanFamily Family, string PackageVersion, int Line, DateOnly Date, bool PowerSaving = true);

/// <summary>A Realtek LAN device whose installed driver is older than the package Realtek lists for its family.</summary>
public sealed record RealtekLanNote(Device Device, string InstalledVersion, RealtekLanRelease Release);

/// <summary>
/// Realtek's PCIe Ethernet adapters: what its download page lists (only a note: the downloads sit behind a captcha, so nothing
/// can be fetched or installed from there), and which of its packages in the Microsoft Update Catalog are worth a look inside.
/// </summary>
public static class RealtekLan
{
    /// <summary>How many packages may be opened for one device during a check.</summary>
    public const int MaxOpened = 2;

    /// <summary>A driver this old, with nothing newer in its own line, may be replaced by the other line's.</summary>
    private const int OldYears = 2;

    /// <summary>The third number of a build without power saving: package 11.031.20 holds driver 1168.31.20.603.</summary>
    private const int NoPowerSavingBuild = 20;

    /// <summary>What the INF names of the builds without power saving end with (<c>rt68cx21x64sta.inf</c>).</summary>
    private const string NoPowerSavingInf = "sta.inf";

    /// <summary>In every hardware ID list of a wired PCI adapter: class 02 (network), subclass 00 (Ethernet). Wi-Fi has 80.</summary>
    private const string EthernetClass = "&CC_0200";

    /// <summary>The network adapter setup class (<c>GUID_DEVCLASS_NET</c>).</summary>
    public static readonly Guid NetClass = new("4d36e972-e325-11ce-bfc1-08002be10318");

    /// <summary>A Realtek PCI(e) network adapter: PCI vendor 10EC in the network adapter class.</summary>
    public static bool IsRealtekLan(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.ClassGuid == NetClass
            && device.HardwareIds.Any(id => id.StartsWith(@"PCI\VEN_10EC&", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A wired one. WHY apart: Realtek's Wi-Fi drivers are other packages, much larger, with other version numbers. WHY also without a
    /// setup class: a device gets that from its driver, so on a fresh Windows an adapter without one has none.
    /// </summary>
    public static bool IsWired(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return (device.ClassGuid is null || device.ClassGuid == NetClass)
            && device.HardwareIds.Any(id => id.StartsWith(@"PCI\VEN_10EC&", StringComparison.OrdinalIgnoreCase))
            && device.HardwareIds.Concat(device.CompatibleIds).Any(id => id.Contains(EthernetClass, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The ID that names only the chip (<c>PCI\VEN_10EC&amp;DEV_8168</c>), or null when the device lists none.</summary>
    public static string? ChipId(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.HardwareIds.Concat(device.CompatibleIds).FirstOrDefault(id =>
            id.StartsWith(@"PCI\VEN_10EC&DEV_", StringComparison.OrdinalIgnoreCase) && id.Count(c => c == '&') == 1);
    }

    /// <summary>
    /// Which of the catalog's versions to open for the device, best first. Never one that is not newer. A maker's driver stays in
    /// its own line (the first number: 10, 1168, 1125 ...). WHY: Realtek keeps both kinds up to date, and the other one has other
    /// features and settings, so nobody should get it only because its number is higher. WHY the other line after all when a
    /// driver is old and its own line has nothing newer: then that line has ended for this chip. A device without a driver, or with the
    /// one that came with Windows, takes the highest version.
    /// </summary>
    public static IReadOnlyList<DriverVersion> WorthOpening(Device device, IEnumerable<DriverVersion> listed, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(listed);
        if (device.Driver is null)
        {
            return device.DriverUnread ? [] : Best(listed);
        }

        if (DriverVersion.ParseOrNull(device.Driver.Version) is not { } installed)
        {
            return [];
        }

        var newer = listed.Where(v => v > installed && !IsOtherBuild(device, v)).ToList();
        var own = newer.Where(v => v.Major == installed.Major).ToList();
        return Best(own.Count > 0 && HasMakersDriver(device) ? own : MayChangeLine(device, today) ? newer : []);

        static IReadOnlyList<DriverVersion> Best(IEnumerable<DriverVersion> versions) => [.. versions.Distinct().OrderDescending().Take(MaxOpened)];
    }

    /// <summary>Whether a driver of another line may be offered when its own has nothing newer, see <see cref="WorthOpening"/>.</summary>
    public static bool MayChangeLine(Device device, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(device);
        return !HasMakersDriver(device) || device.Driver!.Date is not { } date || date < today.AddYears(-OldYears);
    }

    /// <summary>
    /// Whether the adapter runs one of Realtek's builds without power saving. Realtek publishes every release twice, with and without
    /// it; the same chip, the same date, another INF. WHY the version too: a saved list of an older DYDUŚ has no INF name. The third
    /// number is otherwise 50 or a month and day (<c>1168.31.603.2026</c>), so 20 can't be anything else.
    /// </summary>
    public static bool LacksPowerSaving(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return IsWired(device)
            && device.Driver is { } driver
            && IsWithoutPowerSaving(DriverVersion.ParseOrNull(driver.Version), driver.OriginalInf);
    }

    private static bool IsWithoutPowerSaving(DriverVersion? version, string? inf) =>
        inf?.EndsWith(NoPowerSavingInf, StringComparison.OrdinalIgnoreCase) == true
        || (version is { Build: NoPowerSavingBuild } known && InstalledLine(known.ToString()) is not null);

    /// <summary>
    /// Whether a driver is the other one of Realtek's two builds than the adapter runs. WHY never offered, however new: who has the one
    /// without power saving chose it on Realtek's site, mostly against lost connections, and the Microsoft Update Catalog only has the
    /// one with it. Its version number is higher even within one release (1168.31.603.2026 against 1168.31.20.603), so it looked like
    /// an update and turned power saving on again. A driver that came with Windows is neither of the two.
    /// </summary>
    /// <param name="inf">The name of its INF, null while the package is not unpacked: then only the version tells.</param>
    public static bool IsOtherBuild(Device device, DriverVersion offered, string? inf = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        return IsWired(device) && HasMakersDriver(device) && InstalledLine(offered.ToString()) is not null
            && LacksPowerSaving(device) != IsWithoutPowerSaving(offered, inf);
    }

    private static bool HasMakersDriver(Device device) =>
        device.Driver?.InfPath is { } inf && WindowsPath.FileName(inf).StartsWith("oem", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The family and release line of an installed driver's version, or null when it fits neither family. WHY the
    /// version and not the date: the page shows the package version and its release date, and the driver inside a
    /// package is dated earlier than the package, so a date compare would report the newest package as newer forever.
    /// Realtek's releases follow a fixed pattern: NDIS package 10.80 carries <c>10.80.x.x</c>, NetAdapterCx package
    /// 11.031 carries <c>1168.31.x.x</c> (and 1125.31, 1126.31, 1166.31 for other chips). Any other version (e.g. an old driver that came with Windows) is not guessed at.
    /// </summary>
    public static (RealtekLanFamily Family, int Line)? InstalledLine(string? version)
    {
        if (version is null || !Version.TryParse(version, out var parsed) || parsed.Minor < 0)
        {
            return null;
        }

        return parsed.Major switch
        {
            10 => (RealtekLanFamily.Ndis, parsed.Minor),
            >= 1100 and < 1200 => (RealtekLanFamily.NetAdapterCx, parsed.Minor),
            _ => null,
        };
    }

    /// <summary>
    /// A note for every Realtek LAN device whose installed driver belongs to a family the page lists, on an older
    /// release line of the same build (with or without power saving). Devices without a driver, with a driver of another shape, or already on the listed line get none.
    /// </summary>
    public static IReadOnlyList<RealtekLanNote> Compare(IEnumerable<Device> devices, IReadOnlyList<RealtekLanRelease> releases)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(releases);
        var notes = new List<RealtekLanNote>();
        foreach (var device in devices.Where(IsRealtekLan))
        {
            string? version = device.Driver?.Version;
            if (InstalledLine(version) is not { } installed)
            {
                continue;
            }

            var release = releases.Where(r => r.Family == installed.Family && r.PowerSaving != LacksPowerSaving(device)).MaxBy(r => r.Line);
            if (release is not null && release.Line > installed.Line)
            {
                notes.Add(new RealtekLanNote(device, version!, release));
            }
        }

        return notes;
    }

    /// <summary>The release line as text, for logs, e.g. "NDIS 10.80.50 (2026-10-05)".</summary>
    public static string Describe(RealtekLanRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        string family = release.Family == RealtekLanFamily.Ndis ? "NDIS" : "NetAdapterCx";
        return $"{family}{(release.PowerSaving ? "" : " without power saving")} {release.PackageVersion} ({release.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)})";
    }
}
