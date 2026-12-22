using Dydus.Core.DriverPackages;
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
        List<DeviceResult> all = [.. run.Results.Select(r => newer.GetValueOrDefault(r.Device.InstanceId, r)).Concat(outcome.LookedUp.Where(r => !known.Contains(r.Device.InstanceId)))];

        // WHY: Windows made some devices anew under another instance ID; their old one would stay on the list, and what the
        // run did not get to could not be installed from it.
        var taken = all.Select(r => r.Device.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var results = new List<DeviceResult>();
        foreach (var result in all)
        {
            if (now is null || now.Any(d => string.Equals(d.InstanceId, result.Device.InstanceId, StringComparison.OrdinalIgnoreCase)))
            {
                results.Add(result);
            }
            else if (DeviceMatch.Find(result.Device, now, taken) is { } again)
            {
                taken.Add(again.InstanceId);
                results.Add(result with { Device = again, Check = result.Check is { } check ? check with { Device = again } : null });
            }
            else if (!outcome.LookedUp.Any(l => l.Device != result.Device && SameKind(l.Device, result.Device)))
            {
                // Away and not back: what was found for it still counts.
                results.Add(result);
            }
        }

        return Apply(run with { Results = results }, outcome.Entries, now);

        static bool SameKind(Device a, Device b) =>
            a.HardwareIds.Count > 0 && b.HardwareIds.Count > 0 && string.Equals(a.HardwareIds[0], b.HardwareIds[0], StringComparison.OrdinalIgnoreCase);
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
