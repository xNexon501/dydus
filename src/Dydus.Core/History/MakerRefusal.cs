using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Core.History;

/// <summary>
/// Finds an earlier attempt that showed a maker's package (Dell, HP, Lenovo, ASUS, Intel) is not installed on a device as it is now.
/// WHY: the maker's catalog only proposes a package; at install its own INF decides, and that can end with the current
/// driver kept (no INF in the package names the device because the maker's own setup installs it, the INF is not newer
/// than the installed driver, or Windows ranks it as not better). The catalog can't tell, so only an attempt can; once
/// it has, offering the same package again would only repeat the download and end the same way.
/// </summary>
public static class MakerRefusal
{
    /// <summary>The history entry's source for a maker's package, e.g. "HP sp144427": the maker plus its package ID.</summary>
    public static string HistorySource(DriverCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return $"{candidate.Source} {candidate.Id}";
    }

    /// <summary>
    /// The newest entry for <paramref name="device"/> from the same package as <paramref name="candidate"/> that kept the
    /// current driver, when the device still has the driver version that entry kept; otherwise null. A different
    /// installed driver (updated, rolled back, replaced by Windows) may rank differently, so it gets the offer again. Also one whose
    /// package failed a check (<see cref="HistoryEntry.IsUnusableNow"/>).
    /// </summary>
    public static HistoryEntry? Find(IReadOnlyList<HistoryEntry> entries, Device device, DriverCandidate candidate, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(candidate);

        // WHY a device without a driver counts too: a package with nothing for it has nothing the next time either, and its offer would
        // hide another source's driver at every check. A driver whose version is not known is no state to compare.
        string? installed = device.Driver?.Version;
        if (device.Driver is not null && installed is null)
        {
            return null;
        }

        // WHY the package ID and not the offered version: the "not better" entry records the version of the INF that
        // was installed, which may differ from the catalog's. The ID names one release of one package (Dell release
        // ID, HP SoftPaq number, Lenovo package ID), so a newer release of the package is offered again. An older one is not.
        string source = HistorySource(candidate);
        return entries.LastOrDefault(e =>
            (e.KeptOldDriver || e.WasNotForDevice(candidate.Id) || e.IsUnusableNow(now))
            && string.Equals(e.DeviceInstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(e.Source, source, StringComparison.Ordinal)
                || (installed is not null && e.Source.StartsWith(candidate.Source + " ", StringComparison.Ordinal) && CatalogRefusal.CoversOlder(e, candidate, installed)))
            && string.Equals(e.Old.Version, installed, StringComparison.Ordinal));
    }
}
