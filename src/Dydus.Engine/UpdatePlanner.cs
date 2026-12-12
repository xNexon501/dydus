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
    /// <summary>
    /// The install plan from a check. Without <paramref name="deviceIds"/>: every update except the ones
    /// <paramref name="settings"/> ignore and, unless the settings select them, manual-only ones. With it: exactly
    /// those devices, ignored or not (the user named them). Offers whose matched ID another present device shares
    /// are moved to <see cref="UpdatePlan.Skipped"/>.
    /// </summary>
    public static UpdatePlan Plan(CheckRun check, IEnumerable<Device> present, IReadOnlyCollection<string>? deviceIds, AppSettings? settings = null)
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

        var selected = InstallPlan.Select(checks, deviceIds, out var unknown, settings.SelectStorageDrivers);

        // WHY before the prompt: the user should see what will be left out before confirming. The fresh scan right
        // before the install checks it again.
        var items = new List<DeviceUpdateCheck>();
        var skipped = new List<SkippedUpdate>();
        foreach (var item in selected)
        {
            // WHY not for an add-on: it leaves the driver alone, and Windows gives it to every device it fits anyway.
            if (item.MissingAddons.Count == 0 && SharedIdError(item.Device, item.Best!.MatchedId, presentList) is { } shared)
            {
                skipped.Add(new SkippedUpdate(item, shared));
            }
            else
            {
                items.Add(item);
            }
        }

        int manualOnly = settings.SelectStorageDrivers ? 0 : checks.Count(c => c is { Status: UpdateStatus.UpdateAvailable, ManualOnly: true });
        return new UpdatePlan(items, skipped, unknown, manualOnly, ignored);
    }

    /// <summary>Why a package with this matched ID can't be installed on the device, or null when no other device shares it.</summary>
    public static string? SharedIdError(Device device, string matchedId, IEnumerable<Device> present)
    {
        int count = InstallPlan.SharingId(device, matchedId, present).Count;
        return count == 0
            ? null
            : $"{count} other device(s) share the ID {matchedId} and Windows would replace their driver too, without a backup, so it is not installed";
    }
}
