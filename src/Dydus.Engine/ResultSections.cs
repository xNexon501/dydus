using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Engine;

/// <summary>The groups the app shows check results in, in display order.</summary>
public enum ResultSection
{
    /// <summary>The device has a driver problem (e.g. code 28) and an update exists. Selected by default.</summary>
    MissingDriver,

    /// <summary>A regular update. Selected by default.</summary>
    Recommended,

    /// <summary>
    /// The driver is up to date, but an add-on from the opened driver backup is missing. Selected by default.
    /// </summary>
    MissingAddon,

    /// <summary>Manual-only updates (storage controllers). Never selected by default.</summary>
    Optional,

    /// <summary>Matching drivers were found, none newer. Shown collapsed.</summary>
    UpToDate,

    /// <summary>The device has a driver problem and no source offered a driver. Shown without a checkbox.</summary>
    NoDriverFound,

    /// <summary>An update the settings ignore (the device, or this version). Shown collapsed, without a checkbox.</summary>
    Ignored,
}

public static class ResultSections
{
    /// <summary>
    /// The section a device belongs in, or null when it isn't listed: a working device no source had anything
    /// for (most devices; they only count in the summary).
    /// </summary>
    public static ResultSection? Classify(DeviceResult result, AppSettings? settings = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        bool driverProblem = ProblemCodes.IsDriverProblem(result.Device.ProblemCode);
        bool ignored = result.Check is { } check && (settings ?? AppSettings.Default).IgnoreRuleFor(check) is not null;
        return result.Status switch
        {
            DeviceStatus.UpdateAvailable when ignored => ResultSection.Ignored,
            DeviceStatus.UpdateAvailable when result.Check!.ManualOnly => ResultSection.Optional,
            DeviceStatus.UpdateAvailable when result.Check!.MissingAddons.Count > 0 => ResultSection.MissingAddon,
            DeviceStatus.UpdateAvailable when driverProblem => ResultSection.MissingDriver,
            DeviceStatus.UpdateAvailable => ResultSection.Recommended,
            _ when driverProblem => ResultSection.NoDriverFound,
            DeviceStatus.UpToDate => ResultSection.UpToDate,
            _ => null,
        };
    }

    /// <summary>Whether updates in this section start out selected (and get ticked by "Select all").</summary>
    public static bool SelectedByDefault(ResultSection section, AppSettings? settings = null) =>
        section is ResultSection.MissingDriver or ResultSection.Recommended or ResultSection.MissingAddon
        || (section is ResultSection.Optional && (settings ?? AppSettings.Default).SelectStorageDrivers);
}
