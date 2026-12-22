using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Engine;

/// <summary>
/// Devices that share a hardware ID. WHY it matters: Windows installs a package on every device with the ID it is given,
/// so each of them has to be part of the run: it gets its own backup and history entry, and nobody's driver changes
/// without being asked for.
/// </summary>
public static class SharedIds
{
    /// <summary>
    /// The other devices that would get <paramref name="item"/>'s driver too, although <paramref name="planned"/> does not
    /// have them with the same package. Empty: it can be installed. A device that already runs this version, and not one with
    /// an older date, is left out: Windows keeps its driver as it is.
    /// </summary>
    /// <param name="offer">The offer as it goes in: the package's own INF may name another version than the source did.</param>
    public static IReadOnlyList<Device> NotPlanned(DeviceUpdateCheck item, DriverOffer offer, IEnumerable<Device> present, IReadOnlyCollection<DeviceUpdateCheck> planned)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(planned);
        return item.MissingAddons.Count > 0
            ? [] // An add-on leaves the driver alone, and Windows gives it to every device it fits anyway.
            : [.. InstallPlan.SharingId(item.Device, offer.MatchedId, present).Where(d =>
                !(DriverVersion.ParseOrNull(d.Driver?.Version) == offer.Candidate.Version && d.Driver?.Date >= offer.Candidate.Date)
                && !planned.Any(p => IsFor(p, d) && SamePackage(p, item)))];
    }

    /// <summary>The other items of <paramref name="planned"/> that Windows installs together with <paramref name="item"/>.</summary>
    public static IReadOnlyList<DeviceUpdateCheck> Together(DeviceUpdateCheck item, string matchedId, IReadOnlyCollection<DeviceUpdateCheck> planned)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(planned);
        var same = item.MissingAddons.Count > 0 ? [] : planned.Where(p => p != item && SamePackage(p, item)).ToList();
        return same.Count == 0 ? [] : [.. same.Where(p => InstallPlan.SharingId(item.Device, matchedId, [p.Device]).Count > 0)];
    }

    /// <summary>
    /// The updates that can't be installed even when all of <paramref name="updates"/> are chosen, with the number of
    /// devices in the way.
    /// </summary>
    public static IReadOnlyDictionary<DeviceUpdateCheck, int> Blocked(IEnumerable<DeviceUpdateCheck> updates, IReadOnlyCollection<Device> present)
    {
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(present);
        var left = updates.Where(u => u is { Status: UpdateStatus.UpdateAvailable, Best: not null }).ToList();
        var blocked = new Dictionary<DeviceUpdateCheck, int>(ReferenceEqualityComparer.Instance);

        // WHY again until nothing changes: an update that is out takes the ones with it that needed it in the run.
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var update in left.ToList())
            {
                if (NotPlanned(update, update.Best!, present, left) is { Count: > 0 } others)
                {
                    blocked[update] = others.Count;
                    left.Remove(update);
                    changed = true;
                }
            }
        }

        return blocked;
    }

    /// <summary>Why an update with <paramref name="others"/> in the way is not installed.</summary>
    public static string Error(int others, string matchedId) =>
        $"{others} other device(s) share the ID {matchedId} and Windows would replace their driver too, without a backup, so it is not installed";

    private static bool IsFor(DeviceUpdateCheck check, Device device) => string.Equals(check.Device.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase);

    private static bool SamePackage(DeviceUpdateCheck a, DeviceUpdateCheck b) =>
        a.MissingAddons.Count == 0
        && a.Best?.Candidate is { } x
        && b.Best?.Candidate is { } y
        && x.Version == y.Version
        && string.Equals(x.Source, y.Source, StringComparison.Ordinal)
        && string.Equals(x.Id, y.Id, StringComparison.OrdinalIgnoreCase);
}
