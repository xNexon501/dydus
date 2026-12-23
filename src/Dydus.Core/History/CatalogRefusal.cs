using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Core.History;

/// <summary>
/// Finds an earlier attempt after which Windows kept a device's driver, for drivers from Windows Update and the Microsoft
/// Update Catalog (a PC maker's package: <see cref="MakerRefusal"/>). WHY: the check compares IDs, dates and versions, but
/// Windows ranks the package itself and may still prefer the current driver. Without this the same driver would be offered
/// and ticked by every scan, and every install would end the same way.
/// </summary>
public static class CatalogRefusal
{
    /// <summary>The source every package of both is downloaded from, so every such entry names it.</summary>
    private const string CatalogPrefix = "Microsoft Update Catalog ";

    /// <summary>
    /// The newest entry for <paramref name="device"/> with the same driver version that kept the current driver, when the
    /// device still has the driver that entry kept; otherwise null. WHY by version and not by update ID: the catalog lists
    /// the same driver once per Windows version, and Windows Update's ID for it is another one again. An older version than the
    /// refused one is found too (<see cref="CoversOlder"/>).
    /// </summary>
    public static HistoryEntry? Find(IReadOnlyList<HistoryEntry> entries, Device device, DriverCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(candidate);

        if (device.Driver?.Version is not { } installed || candidate.Download is not null)
        {
            return null;
        }

        string version = candidate.Version.ToString();
        return entries.LastOrDefault(e =>
            (e.KeptOldDriver || e.WasNotForDevice(candidate.Id))
            && e.IsDriver
            && string.Equals(e.DeviceInstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase)
            && e.Source.StartsWith(CatalogPrefix, StringComparison.Ordinal)
            && (string.Equals(e.OfferedVersion ?? e.New.Version, version, StringComparison.Ordinal) || CoversOlder(e, candidate, installed))
            && string.Equals(e.Old.Version, installed, StringComparison.Ordinal));
    }

    /// <summary>
    /// The attempt was with a newer driver than <paramref name="candidate"/>, which is an offer only because the maker's drivers
    /// take the place of Windows' general one whatever their number (<see cref="DriverRanker.MakerFirstClasses"/>). WHY: anywhere
    /// else the next older version is not newer than the installed driver and ends the search. Here every scan would offer the one
    /// below the last refused one.
    /// </summary>
    internal static bool CoversOlder(HistoryEntry entry, DriverCandidate candidate, string installed) =>
        entry.KeptOldDriver
        && candidate.Version != default // Not known before a maker's package is unpacked.
        && DriverVersion.ParseOrNull(installed) is { } current
        && candidate.Version <= current
        && DriverVersion.ParseOrNull(entry.OfferedVersion ?? entry.New.Version) is { } refused
        && candidate.Version <= refused;
}
