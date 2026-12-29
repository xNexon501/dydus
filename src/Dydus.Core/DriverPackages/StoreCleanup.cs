using System.Text.RegularExpressions;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.DriverPackages;

/// <summary>One third-party driver package in the driver store, as Windows published it.</summary>
public sealed record StorePackage
{
    /// <summary>The name Windows gave the package's INF in its INF folder, e.g. <c>oem42.inf</c>.</summary>
    public required string PublishedName { get; init; }

    /// <summary>The INF's own file name, as in the package's driver store folder, e.g. <c>iaLPSS2_I2C.inf</c>.</summary>
    public required string OriginalName { get; init; }

    public required DriverInf Inf { get; init; }

    /// <summary>Bytes in the package's driver store folder. Null when the folder could not be read.</summary>
    public long? Size { get; init; }
}

public enum CleanupReason
{
    /// <summary>No device uses the package, and the store holds a newer version of it.</summary>
    OlderVersion,

    /// <summary>
    /// As <see cref="OlderVersion"/>, but the newer version leaves out some of the package's hardware, none of which this PC
    /// knows. WHY apart: makers split a driver (AMD's older cards got a branch of their own), and the old package, often more
    /// than 1 GB, would stay for good. Hardware put in later may be the kind that only the old one covers.
    /// </summary>
    OlderForThisPc,

    /// <summary>Only devices that are not connected use the package. They are uninstalled before it is removed.</summary>
    NotConnectedOnly,
}

/// <summary>
/// A package that may be removed. <see cref="Newer"/> is the newest version in the store (for
/// <see cref="CleanupReason.OlderVersion"/> and <see cref="CleanupReason.OlderForThisPc"/>); <see cref="NotConnectedDevices"/> are the devices that use it (for
/// <see cref="CleanupReason.NotConnectedOnly"/>).
/// </summary>
public sealed record CleanupCandidate(
    StorePackage Package,
    CleanupReason Reason,
    StorePackage? Newer,
    IReadOnlyList<Device> NotConnectedDevices)
{
    /// <summary>
    /// The same package with the same reason: what a removal checks against a fresh read, because the list may be
    /// minutes old and Windows reuses <c>oem&lt;N&gt;.inf</c> names after a package is removed.
    /// </summary>
    public bool SameAs(CleanupCandidate other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return Reason == other.Reason
            && string.Equals(Package.PublishedName, other.Package.PublishedName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Package.OriginalName, other.Package.OriginalName, StringComparison.OrdinalIgnoreCase)
            && Package.Inf.DriverVersion == other.Package.Inf.DriverVersion
            && Package.Inf.DriverDate == other.Package.Inf.DriverDate;
    }

    /// <summary>
    /// The names of <see cref="NotConnectedDevices"/>, each once, with the last time one of that name was connected (null when
    /// Windows doesn't say): the same stick in three ports is three devices.
    /// </summary>
    public IEnumerable<(string Name, DateTimeOffset? Last)> NotConnectedNames() =>
        NotConnectedDevices.GroupBy(d => d.DisplayName).Select(g => (g.Key, g.Max(d => d.LastConnected)));

    /// <summary>An extension INF (it adds to a device's driver and is never a device's own driver).</summary>
    public bool IsExtension => Package.Inf.ExtensionId is not null;

    /// <summary>
    /// Whether the package is chosen for removal unless the user picks otherwise. Not for a package used by devices
    /// that are not connected (the user asks for those on purpose), not for one with hardware the newer version left out, and not for an extension INF: Windows 11 records
    /// the applied extension INFs in <c>DEVPKEY_Device_ExtendedConfigurationIds</c>, and extensions named there are
    /// never listed, but that property has no documentation page and older Windows versions lack it. Without it, a
    /// newer extension that is only staged in the store (not applied yet) makes the applied older one look unused.
    /// </summary>
    public bool ChosenByDefault => Reason == CleanupReason.OlderVersion && !IsExtension;
}

/// <summary>
/// Which third-party driver packages in the driver store can go. Pure logic: reading the store and removing
/// packages is in the Windows project. Only packages Windows will not miss are listed: an older version no device
/// uses, and (when asked for) a package used only by devices that are not connected.
/// </summary>
public static partial class StoreCleanup
{
    /// <summary>Class GUID of extension INFs (Microsoft Learn, "Using an Extension INF File").</summary>
    public static readonly Guid ExtensionClass = new("e2f84ce7-8efa-411c-aa69-97454ca4cb57");

    /// <summary>
    /// Classes whose packages are never removed, besides the boot-critical ones. Printer: print queues use these
    /// packages, not devices, so "no device uses it" says nothing. NetService, NetTrans, NetClient: network
    /// components bound to adapters, not installed on a device either. GUIDs from Microsoft Learn,
    /// "System-Defined Device Setup Classes Available to Vendors".
    /// </summary>
    private static readonly Dictionary<Guid, string> _keptClasses = new()
    {
        [new("4d36e979-e325-11ce-bfc1-08002be10318")] = "Printer",
        [new("4d36e974-e325-11ce-bfc1-08002be10318")] = "NetService",
        [new("4d36e975-e325-11ce-bfc1-08002be10318")] = "NetTrans",
        [new("4d36e973-e325-11ce-bfc1-08002be10318")] = "NetClient",
        [new("4d36e97b-e325-11ce-bfc1-08002be10318")] = "SCSIAdapter",
        [new("4d36e96a-e325-11ce-bfc1-08002be10318")] = "HDC",
    };

    /// <summary>
    /// Every package that may be removed, in name order. <paramref name="present"/> and <paramref name="notPresent"/>
    /// are all devices Windows knows, connected or not (a device that is not connected keeps its driver and comes
    /// back with it). Candidates with <see cref="CleanupReason.NotConnectedOnly"/> are always listed: the caller
    /// shows or hides them.
    /// </summary>
    public static IReadOnlyList<CleanupCandidate> Find(
        IReadOnlyList<StorePackage> packages,
        IReadOnlyCollection<Device> present,
        IReadOnlyCollection<Device> notPresent,
        TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(present);
        ArgumentNullException.ThrowIfNull(notPresent);
        ArgumentNullException.ThrowIfNull(platform);

        var usedByPresent = UsedPackages(present);

        // WHY any device, connected or not: an extension INF applied to a device that is not connected is applied
        // again when it comes back, and uninstalling that device is only offered for its own driver package.
        var appliedExtensions = new HashSet<string>(present.Concat(notPresent).SelectMany(d => d.ExtensionInfs), StringComparer.OrdinalIgnoreCase);
        var notPresentUsers = notPresent
            .Where(d => d.Driver?.InfPath is not null)
            .ToLookup(d => WindowsPath.FileName(d.Driver!.InfPath!), StringComparer.OrdinalIgnoreCase);
        var allDevices = present.Concat(notPresent).ToList();
        var unread = allDevices.Where(d => d.DriverUnread).ToList();
        var removable = packages.Where(MayRemove).ToList();
        var result = new List<CleanupCandidate>();
        foreach (var package in removable)
        {
            if (unread.Any(d => MayUse(d, package)))
            {
                continue;
            }

            if (usedByPresent.Contains(package.PublishedName) || appliedExtensions.Contains(package.PublishedName))
            {
                continue;
            }

            if (notPresentUsers[package.PublishedName].ToList() is { Count: > 0 } devices)
            {
                result.Add(new CleanupCandidate(package, CleanupReason.NotConnectedOnly, null, devices));
                continue;
            }

            var newest = package.Inf.ExtensionId is not null
                ? NewestExtensionCovering(package, removable, allDevices, platform)
                : NewestVersionOf(package, removable, platform);
            if (newest is not null)
            {
                result.Add(new CleanupCandidate(package, CleanupReason.OlderVersion, newest, []));
            }
            else if (package.Inf.ExtensionId is null && NewestVersionForThisPc(package, removable, allDevices, usedByPresent, platform) is { } newer)
            {
                result.Add(new CleanupCandidate(package, CleanupReason.OlderForThisPc, newer, []));
            }
        }

        return [.. result
            .OrderBy(c => c.Package.OriginalName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Package.Inf.DriverVersion)];
    }

    /// <summary>
    /// Whether the device uses the package, or could: when Windows did not say what the device has, every package that knows
    /// it counts, and any package at all when its IDs could not be read either.
    /// </summary>
    public static bool MayUse(Device device, StorePackage package)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(package);
        return device.UsesInf(package.PublishedName)
            || (device.DriverUnread && (device.HardwareIds.Count == 0 || package.Inf.AllDeviceIds().Overlaps(device.HardwareIds.Concat(device.CompatibleIds))));
    }

    /// <summary>Bytes of the given candidates' store folders (unknown sizes count as 0).</summary>
    public static long TotalSize(IEnumerable<CleanupCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return candidates.Sum(c => c.Package.Size ?? 0);
    }

    /// <summary>Bytes as "840 KB", "12.5 MB" or "1.2 GB" (1024-based, like File Explorer).</summary>
    /// <param name="bytes">The size.</param>
    /// <param name="culture">Writes the number.</param>
    /// <param name="language">Two-letter code of the language the unit is written in.</param>
    public static string FormatSize(long bytes, IFormatProvider culture, string language = "en")
    {
        var units = SizeUnits.In(language);
        return bytes switch
        {
            < 1024 * 1024 => string.Format(culture, "{0:0} {1}", Math.Ceiling(bytes / 1024.0), units.Kilobytes),
            < 1024L * 1024 * 1024 => string.Format(culture, "{0:0.0} {1}", bytes / (1024.0 * 1024.0), units.Megabytes),
            _ => string.Format(culture, "{0:0.0} {1}", bytes / (1024.0 * 1024.0 * 1024.0), units.Gigabytes),
        };
    }

    /// <summary>
    /// Whether the package may be a candidate at all. Never: a package of a kept class (see <see cref="_keptClasses"/>
    /// and <see cref="DriverRanker.BootCriticalClasses"/>) or without any class, without a parsable
    /// <c>DriverVer</c> (newer can't be proven), or without device IDs in its models (it installs no device, e.g. a
    /// software component: "no device uses it" proves nothing).
    /// </summary>
    internal static bool MayRemove(StorePackage package)
    {
        var inf = package.Inf;
        if (inf.ClassGuid is null && string.IsNullOrWhiteSpace(inf.Class))
        {
            return false;
        }

        // WHY the GUID or the name: either one naming a kept class keeps the package, so a missing or odd line in
        // the INF can't make it removable.
        bool kept = (inf.ClassGuid is { } guid && (_keptClasses.ContainsKey(guid) || DriverRanker.BootCriticalClasses.Contains(guid)))
            || (inf.Class is { } name && _keptClasses.Values.Any(v => v.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)));
        return !kept
            && inf.DriverVersion is not null
            && inf.DriverDate is not null
            && inf.AllDeviceIds().Count > 0;
    }

    /// <summary>
    /// The newest other package with the same original INF name (see <see cref="SameDriverName"/>), provider and class that is newer than
    /// <paramref name="package"/> (version first, then date) and supports all of its hardware, or null. WHY the
    /// name, provider and class: two vendors can ship an INF with the same file name, and only the same vendor's newer
    /// package replaces the old one. WHY all of its hardware: a newer version can drop old devices (e.g. a graphics
    /// driver that no longer covers an old chip); the old package is then the only driver for them.
    /// </summary>
    private static StorePackage? NewestVersionOf(StorePackage package, IReadOnlyList<StorePackage> packages, TargetPlatform platform)
    {
        var olderIds = ModelIds(package.Inf, platform);
        return NewerVersionsOf(package, packages).FirstOrDefault(p => ModelIds(p.Inf, platform).IsSupersetOf(olderIds));
    }

    /// <summary>
    /// The newest version of the package's driver that matches every device this PC knows that the package matches. When a driver
    /// was split, so that no single one does: the newest of those that do together; else null.
    /// </summary>
    /// <remarks>
    /// WHY the parts of a split one only when a connected device uses them: one that isn't used may be on the list itself, and with
    /// both ticked a device could lose its last driver, although this package's row said that it is supported.
    /// </remarks>
    private static StorePackage? NewestVersionForThisPc(StorePackage package, IReadOnlyList<StorePackage> packages, IReadOnlyList<Device> devices, HashSet<string> usedByPresent, TargetPlatform platform)
    {
        var newer = NewerVersionsOf(package, packages).ToList();
        if (newer.Find(p => CoverKnownDevices([p], package, devices, platform)) is { } one)
        {
            return one;
        }

        var used = newer.Where(p => usedByPresent.Contains(p.PublishedName)).ToList();
        return used.Count > 0 && CoverKnownDevices(used, package, devices, platform) ? used[0] : null;
    }

    /// <summary>The newer versions of the package's driver, newest first: same name, provider and class.</summary>
    private static IEnumerable<StorePackage> NewerVersionsOf(StorePackage package, IReadOnlyList<StorePackage> packages) =>
        string.IsNullOrWhiteSpace(package.Inf.Provider) ? [] : packages
            .Where(p => p.Inf.ExtensionId is null
                && SameDriverName(p.OriginalName, package.OriginalName)
                && string.Equals(p.Inf.Provider?.Trim(), package.Inf.Provider.Trim(), StringComparison.OrdinalIgnoreCase)
                && SameClass(p.Inf, package.Inf)
                && CompareVersionThenDate(p.Inf, package.Inf) > 0)
            .OrderByDescending(p => p.Inf.DriverVersion)
            .ThenByDescending(p => p.Inf.DriverDate);

    /// <summary>Whether every known device that <paramref name="older"/> matches is matched by one of <paramref name="newer"/> too.</summary>
    private static bool CoverKnownDevices(IReadOnlyList<StorePackage> newer, StorePackage older, IReadOnlyList<Device> devices, TargetPlatform platform)
    {
        var olderIds = ModelIds(older.Inf, platform);
        var newerIds = newer.Select(p => ModelIds(p.Inf, platform)).ToList();
        return devices
            .Select(d => d.HardwareIds.Concat(d.CompatibleIds).ToList())
            .Where(ids => ids.Any(olderIds.Contains))
            .All(ids => newerIds.Any(n => ids.Any(n.Contains)));
    }

    /// <summary>
    /// For an extension INF: the newest package with the same <c>ExtensionId</c> when, for every device the older one
    /// matches, a newer one with that ID matches too; else null. WHY: the property naming the applied extension INFs
    /// (see <see cref="CleanupCandidate.ChosenByDefault"/>) is undocumented and missing before Windows 11. Microsoft
    /// Learn ("Using an Extension INF File"): among the extension INFs with one ExtensionId that match a device, PnP
    /// installs only the one with the highest DriverVer, date first, then version. So when a newer one matches every
    /// such device, the older one is applied to none.
    /// </summary>
    private static StorePackage? NewestExtensionCovering(
        StorePackage package,
        IReadOnlyList<StorePackage> packages,
        IReadOnlyList<Device> devices,
        TargetPlatform platform)
    {
        var newer = packages
            .Where(p => p.Inf.ExtensionId == package.Inf.ExtensionId && CompareDateThenVersion(p.Inf, package.Inf) > 0)
            .OrderByDescending(p => p.Inf.DriverDate)
            .ThenByDescending(p => p.Inf.DriverVersion)
            .ToList();
        return newer.Count > 0 && CoverKnownDevices(newer, package, devices, platform) ? newer[0] : null;
    }

    /// <summary>
    /// Whether two INF names are one driver across releases: the same name, or AMD's graphics INFs, which carry the
    /// release number in the name (<c>u0206089.inf</c> then <c>u0206915.inf</c>, <c>amdwin-u0206089.inf</c> then
    /// <c>amdwin-u0206915.inf</c>). WHY only these two shapes: with the same name for every release an old AMD display
    /// package (about 1.2 GB) was never listed. Provider, class and "covers all its hardware" still have to match.
    /// </summary>
    internal static bool SameDriverName(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ma = AmdReleaseInf().Match(a);
        var mb = AmdReleaseInf().Match(b);
        return ma.Success && mb.Success && string.Equals(ma.Groups["prefix"].Value, mb.Groups["prefix"].Value, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^(?<prefix>amdwin-)?u\d{7}\.inf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AmdReleaseInf();

    /// <summary>The hardware and compatible IDs of the models sections Windows would use on this platform.</summary>
    private static HashSet<string> ModelIds(DriverInf inf, TargetPlatform platform) =>
        new(inf.GetModels(platform).SelectMany(m => m.DeviceIds), StringComparer.OrdinalIgnoreCase);

    /// <summary>Published INF names (<c>oem&lt;N&gt;.inf</c>) that are the driver of at least one of the devices.</summary>
    private static HashSet<string> UsedPackages(IEnumerable<Device> devices) =>
        new(
            devices.Where(d => d.Driver?.InfPath is not null).Select(d => WindowsPath.FileName(d.Driver!.InfPath!)),
            StringComparer.OrdinalIgnoreCase);

    private static bool SameClass(DriverInf a, DriverInf b) =>
        a.ClassGuid is { } ga && b.ClassGuid is { } gb
            ? ga == gb
            : string.Equals(a.Class?.Trim(), b.Class?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static int CompareVersionThenDate(DriverInf a, DriverInf b)
    {
        int byVersion = a.DriverVersion!.Value.CompareTo(b.DriverVersion!.Value);
        return byVersion != 0 ? byVersion : a.DriverDate!.Value.CompareTo(b.DriverDate!.Value);
    }

    private static int CompareDateThenVersion(DriverInf a, DriverInf b)
    {
        int byDate = a.DriverDate!.Value.CompareTo(b.DriverDate!.Value);
        return byDate != 0 ? byDate : a.DriverVersion!.Value.CompareTo(b.DriverVersion!.Value);
    }
}
