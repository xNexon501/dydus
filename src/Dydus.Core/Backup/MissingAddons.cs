using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Backup;

/// <summary>An extension INF of a backup, as its INF describes itself on this platform.</summary>
public sealed record AddonExtension(Guid ExtensionId, DriverCandidate Candidate);

/// <summary>
/// Which extension INFs of a backup a device lacks although its driver is already as new as the backup's. WHY it
/// matters: after a reinstall Windows Update often brings the driver by itself, and Windows doesn't apply an extension
/// INF that reaches the driver store later, not even after a restart (seen on Windows 11). It has to be installed.
/// </summary>
public static class MissingAddons
{
    /// <summary>
    /// Whether this Windows records which extension INFs it applied. WHY read from the devices and not from a build
    /// number: the record is undocumented. Windows 10 was seen without it.
    /// </summary>
    public static bool AreRecorded(IEnumerable<Device> present)
    {
        ArgumentNullException.ThrowIfNull(present);
        return present.Any(d => d.ExtensionConfigurations.Count > 0);
    }

    /// <summary>
    /// For every extension of <paramref name="extensions"/> that fits the device: the newest one, unless the device
    /// has it or a newer one. Microsoft Learn ("Using an Extension INF File"): a device gets one INF per
    /// <c>ExtensionId</c>, chosen by date, then by version.
    /// </summary>
    /// <param name="store">The third-party packages in the driver store.</param>
    /// <param name="recorded">
    /// <see cref="AreRecorded"/>. When false, an extension that is in the store counts as applied: whether it really
    /// is can't be known, and offering it on every restore would be wrong most of the time.
    /// </param>
    public static IReadOnlyList<DriverOffer> Find(
        Device device, IEnumerable<AddonExtension> extensions, IReadOnlyList<StorePackage> store, bool recorded, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(extensions);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(platform);

        // WHY all compatible IDs, unlike for a driver: an extension never replaces anything, and Windows matches it on
        // both kinds.
        List<string> ids = [.. device.HardwareIds, .. device.CompatibleIds];
        var applied = device.ExtensionInfs.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var has = store.Where(p => p.Inf.ExtensionId is not null
            && (recorded
                ? applied.Contains(p.PublishedName)
                : p.Inf.GetModels(platform).SelectMany(m => m.DeviceIds).Any(id => ids.Contains(id, StringComparer.OrdinalIgnoreCase)))).ToList();
        return [.. extensions
            .Select(e => (Extension: e, Index: ids.FindIndex(id => e.Candidate.HardwareIds.Contains(id, StringComparer.OrdinalIgnoreCase))))
            .Where(m => m.Index >= 0)
            .GroupBy(m => m.Extension.ExtensionId)
            .Select(g => g.OrderByDescending(m => m.Extension.Candidate.Date).ThenByDescending(m => m.Extension.Candidate.Version).First())
            .Where(m => !has.Any(p => p.Inf.ExtensionId == m.Extension.ExtensionId && IsAsNew(p, m.Extension.Candidate)))
            .OrderBy(m => m.Extension.Candidate.Title, StringComparer.OrdinalIgnoreCase)
            .Select(m => new DriverOffer(m.Extension.Candidate, ids[m.Index], m.Index))];
    }

    private static bool IsAsNew(StorePackage package, DriverCandidate candidate) =>
        package.Inf.DriverDate is { } date
        && package.Inf.DriverVersion is { } version
        && (date, version).CompareTo((candidate.Date, candidate.Version)) >= 0;
}
