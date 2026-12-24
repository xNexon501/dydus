using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Engine;

public sealed record SkippedUpdate(DeviceUpdateCheck Check, string Reason);

/// <param name="Items">What will be installed, in install order.</param>
/// <param name="Skipped">Selected, but refused before the run (shown to the user before they confirm).</param>
/// <param name="UnknownIds">Named devices that have no update.</param>
/// <param name="ManualOnlyAvailable">
/// Updates for "manual only" devices (storage controllers) left out of a plan without a device list; 0 when the
/// settings select them like the others.
/// </param>
/// <param name="Ignored">Updates left out of a plan without a device list because the settings ignore them.</param>
public sealed record UpdatePlan(
    IReadOnlyList<DeviceUpdateCheck> Items,
    IReadOnlyList<SkippedUpdate> Skipped,
    IReadOnlyList<string> UnknownIds,
    int ManualOnlyAvailable,
    int Ignored = 0);

public static class UpdatePlanner
{
    /// <summary>The device has no driver, or Windows says that its driver is the problem.</summary>
    public static bool IsMissing(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return (device.Driver is null && !device.DriverUnread) || ProblemCodes.IsDriverProblem(device.ProblemCode);
    }

    /// <summary>
    /// The install plan from a check. Without <paramref name="deviceIds"/>: every update except the ones
    /// <paramref name="settings"/> ignore and, unless the settings select them, manual-only ones. With it: exactly
    /// those devices, ignored or not (the user named them). Offers that would also change a device outside the plan
    /// (<see cref="SharedIds"/>) are moved to <see cref="UpdatePlan.Skipped"/>.
    /// </summary>
    /// <param name="onlyMissing">
    /// Leaves out every device that has a working driver (<see cref="IsMissing"/>), unless its update goes in together with a missing one.
    /// </param>
    public static UpdatePlan Plan(CheckRun check, IEnumerable<Device> present, IReadOnlyCollection<string>? deviceIds, AppSettings? settings = null, bool onlyMissing = false)
    {
        ArgumentNullException.ThrowIfNull(check);
        settings ??= AppSettings.Default;
        var presentList = present.ToList();
        var checks = check.Results.Select(r => r.Check).OfType<DeviceUpdateCheck>().ToList();
        int ignored = 0;
        if (deviceIds is null)
        {
            ignored = checks.Count(c => settings.IgnoreRuleFor(c) is not null);
            checks = [.. checks.Where(c => settings.IgnoreRuleFor(c) is null)];
        }

        if (onlyMissing)
        {
            // WHY also what goes in together with a missing one: Windows installs a package on every device it fits, so without
            // the working twin the missing driver would be blocked.
            var missing = checks.Where(c => IsMissing(c.Device)).ToList();
            var twins = missing.Where(c => c.Best is not null).SelectMany(c => SharedIds.Together(c, c.Best!.MatchedId, checks));
            checks = [.. missing.Union(twins)];
        }

        var selected = InstallPlan.Select(checks, deviceIds, out var unknown, settings.SelectStorageDrivers);

        // WHY before the prompt: the user should see what will be left out before confirming. The fresh scan right
        // before the install checks it again.
        var blocked = SharedIds.Blocked(selected, presentList);
        List<DeviceUpdateCheck> items = [.. selected.Where(i => !blocked.ContainsKey(i))];
        List<SkippedUpdate> skipped = [.. selected.Where(blocked.ContainsKey).Select(i => new SkippedUpdate(i, SharedIds.Error(blocked[i], i.Best!.MatchedId)))];
        int manualOnly = settings.SelectStorageDrivers ? 0 : checks.Count(c => c is { Status: UpdateStatus.UpdateAvailable, ManualOnly: true });
        return new UpdatePlan(items, skipped, unknown, manualOnly, ignored);
    }
}
