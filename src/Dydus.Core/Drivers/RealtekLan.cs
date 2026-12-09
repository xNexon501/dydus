using System.Globalization;
using Dydus.Core.Hardware;

namespace Dydus.Core.Drivers;

/// <summary>Realtek's two Windows driver lines for its PCIe Ethernet controllers.</summary>
public enum RealtekLanFamily
{
    /// <summary>The NDIS driver (Windows 10 and 11). Package <c>10.NN.x</c>, INF <c>DriverVer</c> <c>10.NN.x.x</c>.</summary>
    Ndis,

    /// <summary>The NetAdapterCx driver (Windows 11 only). Package <c>11.0NN.x</c>, INF <c>DriverVer</c> <c>1168.NN.x.x</c>.</summary>
    NetAdapterCx,
}

/// <summary>A driver package Realtek lists on its download page.</summary>
/// <param name="PackageVersion">As the page shows it, e.g. <c>10.80.50</c>.</param>
/// <param name="Line">The number that tells releases of one family apart (80 in <c>10.80.50</c>, 31 in <c>11.031.50</c>).</param>
public sealed record RealtekLanRelease(RealtekLanFamily Family, string PackageVersion, int Line, DateOnly Date);

/// <summary>A Realtek LAN device whose installed driver is older than the package Realtek lists for its family.</summary>
public sealed record RealtekLanNote(Device Device, string InstalledVersion, RealtekLanRelease Release);

/// <summary>
/// Compares Realtek PCIe Ethernet devices with what Realtek's download page lists. Only a note: Realtek's downloads sit
/// behind a captcha, so nothing can be fetched or installed from there.
/// </summary>
public static class RealtekLan
{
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
    /// The family and release line of an installed driver's version, or null when it fits neither family. WHY the
    /// version and not the date: the page shows the package version and its release date, and the driver inside a
    /// package is dated earlier than the package, so a date compare would report the newest package as newer forever.
    /// Realtek's releases follow a fixed pattern: NDIS package 10.80 carries <c>10.80.x.x</c>, NetAdapterCx package
    /// 11.031 carries <c>1168.31.x.x</c>. Any other version (e.g. an old driver that came with Windows) is not guessed at.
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
            1168 => (RealtekLanFamily.NetAdapterCx, parsed.Minor),
            _ => null,
        };
    }

    /// <summary>
    /// A note for every Realtek LAN device whose installed driver belongs to a family the page lists, on an older
    /// release line. Devices without a driver, with a driver of another shape, or already on the listed line get none.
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

            var release = releases.Where(r => r.Family == installed.Family).MaxBy(r => r.Line);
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
        return $"{family} {release.PackageVersion} ({release.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)})";
    }
}
