using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Engine;

/// <summary>The groups of the app's results screen, in display order.</summary>
public enum ResultGroup
{
    /// <summary>Devices without a working driver that one was found for.</summary>
    MissingDriver,

    /// <summary>Newer drivers, also the ones that are not ticked by themselves (storage controllers).</summary>
    Updates,

    /// <summary>Add-ons of a driver missing after a restore from a backup.</summary>
    MissingAddon,

    /// <summary>Devices that don't work although they have the newest driver the sources know.</summary>
    NotWorking,

    /// <summary>Devices without a working driver that nothing was found for.</summary>
    NoDriverFound,

    /// <summary>A driver exists, but it can't be installed on this device alone.</summary>
    NotInstallable,
    UpToDate,
    Ignored,
}

/// <summary>
/// Puts check results into <see cref="ResultGroup"/>s. WHY next to <see cref="ResultSections"/>: those say what may be
/// ticked by default; a group's number also has to match what the user can really install from it.
/// </summary>
public static class ResultGroups
{
    /// <summary>The group of a device, or null when it isn't listed (see <see cref="ResultSections.Classify"/>).</summary>
    /// <param name="blocked">See <see cref="Blocked"/>.</param>
    public static ResultGroup? Of(DeviceResult result, IReadOnlyDictionary<DeviceUpdateCheck, int> blocked, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(blocked);
        return ResultSections.Classify(result, settings) switch
        {
            ResultSection.Ignored => ResultGroup.Ignored,
            ResultSection.UpToDate => ResultGroup.UpToDate,
            ResultSection.NoDriverFound => result is { Status: DeviceStatus.UpToDate, Device.Driver: not null } ? ResultGroup.NotWorking : ResultGroup.NoDriverFound,
            null => null,
            _ when result.Check is { } check && blocked.ContainsKey(check) => ResultGroup.NotInstallable,
            ResultSection.MissingAddon => ResultGroup.MissingAddon,
            ResultSection.MissingDriver => ResultGroup.MissingDriver,
            _ => ResultGroup.Updates,
        };
    }

    /// <summary>
    /// The updates that can't be installed, because Windows would also change the driver of devices that have no such
    /// update (<see cref="SharedIds.Blocked"/>); an ignored one counts as such a device.
    /// </summary>
    public static IReadOnlyDictionary<DeviceUpdateCheck, int> Blocked(IEnumerable<DeviceResult> results, IReadOnlyCollection<Device> present, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return SharedIds.Blocked(results.Select(r => r.Check).OfType<DeviceUpdateCheck>().Where(c => settings.IgnoreRuleFor(c) is null), present);
    }
}
