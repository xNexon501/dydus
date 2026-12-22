using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;

namespace Dydus.Engine;

/// <summary>
/// A check's results after an update run, without asking the sources again. WHY: what was not installed (stopped, or
/// failed) is still the same offer, and a whole new scan only to get back to it takes a minute.
/// </summary>
public static class RunAftermath
{
    /// <param name="outcome">What came of the run, with what it looked up at its end.</param>
    /// <param name="now">The devices after the run, or null when they could not be read.</param>
    /// <returns>
    /// <paramref name="run"/> with the devices as they are now: a driver that was installed, or that Windows kept, is no
    /// longer offered; everything else stays. Devices that appeared in the run and were looked up are added.
    /// </returns>
    public static CheckRun Apply(CheckRun run, UpdateOutcome outcome, IReadOnlyList<Device>? now)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(run);
        var newer = outcome.LookedUp.ToDictionary(r => r.Device.InstanceId, StringComparer.OrdinalIgnoreCase);
        var known = run.Results.Select(r => r.Device.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var all = run.Results.Select(r => newer.GetValueOrDefault(r.Device.InstanceId, r)).Concat(outcome.LookedUp.Where(r => !known.Contains(r.Device.InstanceId)));
        if (now is not null)
        {
            // WHY out: Windows made the device anew under another instance ID, and its old one would stay on the list.
            var gone = now.Where(d => !known.Contains(d.InstanceId) && d.HardwareIds.Count > 0).Select(d => d.HardwareIds[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var here = now.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            all = all.Where(r => here.Contains(r.Device.InstanceId) || r.Device.HardwareIds.Count == 0 || !gone.Contains(r.Device.HardwareIds[0]));
        }

        return Apply(run with { Results = [.. all] }, outcome.Entries, now);
    }

    /// <inheritdoc cref="Apply(CheckRun, UpdateOutcome, IReadOnlyList{Device}?)"/>
    /// <param name="entries">The history entries of what was installed or put back.</param>
    public static CheckRun Apply(CheckRun run, IReadOnlyList<HistoryEntry> entries, IReadOnlyList<Device>? now)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(entries);
        var present = (now ?? []).ToDictionary(d => d.InstanceId, StringComparer.OrdinalIgnoreCase);
        var results = new List<DeviceResult>(run.Results.Count);
        foreach (var result in run.Results)
        {
            if (entries.LastOrDefault(e => string.Equals(e.DeviceInstanceId, result.Device.InstanceId, StringComparison.OrdinalIgnoreCase)) is not { } entry)
            {
                results.Add(result);
                continue;
            }

            var device = DeviceAfter(entry, result.Device, present.GetValueOrDefault(result.Device.InstanceId));
            if (entry.Result is InstallResult.Installed or InstallResult.RebootRequired or InstallResult.KeptCurrent or InstallResult.RolledBack)
            {
                results.Add(new DeviceResult(device, new DeviceUpdateCheck(device, UpdateStatus.UpToDate, null, result.Check?.ManualOnly ?? false, []), null, NotChecked: false));
            }
            else
            {
                results.Add(result with { Device = device, Check = result.Check is { } check ? check with { Device = device } : null });
            }
        }

        return run with { Results = results };
    }

    /// <summary>
    /// A device after the install or rollback in <paramref name="entry"/>. WHY not always what Windows says now: until a
    /// restart it still names the old driver, and a device can be away for a moment after its driver was replaced; the
    /// entry says what it has then.
    /// </summary>
    /// <param name="now">The device from a fresh scan, or null when it is not there or nothing could be read.</param>
    public static Device DeviceAfter(HistoryEntry entry, Device before, Device? now)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(before);
        bool changed = entry is { IsDriver: true, Result: InstallResult.Installed or InstallResult.RebootRequired or InstallResult.RolledBack };
        return changed && (now is null || entry.Result == InstallResult.RebootRequired)
            ? (now ?? before) with
            {
                ProblemCode = null,
                Driver = new InstalledDriver { Version = entry.New.Version, Date = entry.New.Date, Provider = entry.New.Provider, InfPath = entry.New.InfName },
            }
            : now ?? before;
    }

    /// <summary>
    /// How many devices are there now that the check did not see. WHY: a chipset or USB driver makes Windows find what is
    /// behind it, and those devices may need drivers of their own.
    /// </summary>
    public static int NewDevices(IReadOnlyList<Device> before, IReadOnlyList<Device> now)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(now);
        var known = before.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // WHY only ones with a driver problem: an update also replaces software devices, which get new IDs each time.
        return now.Count(d => !known.Contains(d.InstanceId) && ProblemCodes.IsDriverProblem(d.ProblemCode));
    }
}
