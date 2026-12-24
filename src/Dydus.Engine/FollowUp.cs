using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Settings;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// The look for more at the end of a run. WHY: a chipset or audio driver makes Windows find or change the devices behind
/// it, and those needed another scan and another install before. What the user left out on purpose stays out.
/// </summary>
/// <param name="check">The check the run was made from.</param>
/// <param name="dump">The devices it looked at.</param>
/// <param name="settings">Decide what is installed without a question, as they decide what is ticked after a check.</param>
/// <param name="onlyMissing">The user wanted missing drivers only, so what is found for a device with a working one stays out.</param>
public sealed class FollowUp(CheckRun check, HardwareDump dump, AppSettings settings, bool onlyMissing = false)
{
    /// <summary>How long the connection may take to come back after a network driver was installed.</summary>
    private static readonly TimeSpan _internetWait = TimeSpan.FromSeconds(20);

    private readonly Dictionary<string, DeviceResult> _lookedUp = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<Device> _before = dump.Devices;

    /// <summary>The check did not get an answer for every device.</summary>
    public bool HasUnchecked => check.Results.Any(r => r.CatalogPending || r.Error is not null);

    /// <param name="planned">What the run had to do so far, with the instance ID each device had in the plan.</param>
    /// <param name="entries">What came of it.</param>
    /// <returns>The drivers to go on with, and everything looked up at the end of this run so far.</returns>
    internal async Task<(IReadOnlyList<DeviceUpdateCheck> Items, IReadOnlyList<DeviceResult> LookedUp)> FindAsync(
        IReadOnlyList<(string PlannedId, DeviceUpdateCheck Item)> planned,
        IReadOnlyList<HistoryEntry> entries,
        TargetPlatform platform,
        InstallHistory history,
        Action<string>? log,
        CancellationToken ct)
    {
        // WHY first: a device whose install Windows is still busy with looks like one without a driver.
        await Task.Run(DeviceActions.WaitForInstalls, ct).WaitAsync(ct).ConfigureAwait(false);
        var now = DeviceScanner.Scan();
        var checkedIds = check.Results.Select(r => r.Device.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<DeviceResult> results =
        [
            .. check.Results.Select(r => _lookedUp.GetValueOrDefault(r.Device.InstanceId, r)),
            .. _lookedUp.Values.Where(r => !checkedIds.Contains(r.Device.InstanceId)),
        ];
        var plannedIds = planned.SelectMany(p => new[] { p.PlannedId, p.Item.Device.InstanceId }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var todo = ToLookUp(results, _before, now, plannedIds, entries, settings);
        if (todo.Count == 0)
        {
            _before = now;
            log?.Invoke("Nothing new after the installs");
            return ([], [.. _lookedUp.Values]);
        }

        log?.Invoke($"New, changed or not checked yet, looked up now: {string.Join(", ", todo.Select(d => d.DisplayName))}");
        if (planned.Any(p => InstallPlan.WaitsForAllDownloads(p.Item.Device.ClassName)))
        {
            await Connectivity.WaitForInternetAsync(_internetWait, ct).ConfigureAwait(false);
        }

        var run = await UpdateChecker.CheckAgainAsync(dump with { Devices = now }, todo, platform, history, log, ct).ConfigureAwait(false);

        // WHY only now: after a look that failed, the next one has to find the same devices again.
        _before = now;
        foreach (var result in run.Results)
        {
            _lookedUp[result.Device.InstanceId] = result;
        }

        foreach (string note in run.Notes)
        {
            log?.Invoke(note);
        }

        return (UpdatePlanner.Plan(run, now, deviceIds: null, settings, onlyMissing).Items, [.. _lookedUp.Values]);
    }

    /// <summary>The devices that need a look: new ones, changed ones, and the ones the check got no answer for.</summary>
    /// <param name="results">The check's results, with later ones in their place.</param>
    /// <param name="before">The devices those results are about.</param>
    /// <param name="plannedIds">Instance IDs of the devices the run had a driver for.</param>
    internal static IReadOnlyList<Device> ToLookUp(
        IReadOnlyList<DeviceResult> results,
        IReadOnlyList<Device> before,
        IReadOnlyList<Device> now,
        IReadOnlySet<string> plannedIds,
        IReadOnlyList<HistoryEntry> entries,
        AppSettings settings)
    {
        var known = before.DistinctBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase).ToDictionary(d => d.InstanceId, StringComparer.OrdinalIgnoreCase);
        var tried = entries.GroupBy(e => e.DeviceInstanceId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last().Result, StringComparer.OrdinalIgnoreCase);
        var unanswered = results.Where(r => r.CatalogPending || r.Error is not null).Select(r => r.Device.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // WHY by hardware ID: Windows may make a device anew under another instance ID, and what the user did not tick must
        // not come back as a new device.
        var leftOut = results
            .Where(r => r.Status == DeviceStatus.UpdateAvailable && r.Device.HardwareIds.Count > 0 && !plannedIds.Contains(r.Device.InstanceId))
            .Select(r => r.Device.HardwareIds[0])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The same for a device that is ignored: the rule names its old instance ID.
        var here = now.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ignored = settings.Ignored.Select(r => r.DeviceInstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        leftOut.UnionWith(before.Where(d => !here.Contains(d.InstanceId) && ignored.Contains(d.InstanceId) && d.HardwareIds.Count > 0).Select(d => d.HardwareIds[0]));
        return [.. UpdateChecker.Checkable(now).Devices.Where(IsDue)];

        bool IsDue(Device device)
        {
            if (leftOut.Contains(device.HardwareIds[0]))
            {
                return false;
            }

            var was = known.GetValueOrDefault(device.InstanceId);
            bool sameIds = was is not null && was.HardwareIds.SequenceEqual(device.HardwareIds, StringComparer.OrdinalIgnoreCase);
            if (tried.TryGetValue(device.InstanceId, out var result))
            {
                // WHY not again after a failure: the same offer would fail the same way. Installed: only when the driver
                // made another device of it.
                return result is InstallResult.Installed && !sameIds;
            }

            return !sameIds
                || unanswered.Contains(device.InstanceId)
                || was!.Driver != device.Driver
                || (was.ProblemCode != device.ProblemCode && ProblemCodes.IsDriverProblem(device.ProblemCode));
        }
    }
}
