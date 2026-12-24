using Dydus.Core;
using Dydus.Core.DriverPackages;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>What the driver store holds that may go. <see cref="Unread"/> are packages that could not be read.</summary>
public sealed record CleanupList(IReadOnlyList<CleanupCandidate> Candidates, IReadOnlyList<UnreadPackage> Unread, int PackageCount);

public enum PackageRemovalResult
{
    Removed,

    /// <summary>Kept because a device still uses it (seen right before the removal, or after Windows kept it).</summary>
    InUse,

    /// <summary>The package is no longer a candidate (the store or the devices changed since the list was read). Nothing was changed.</summary>
    Changed,

    Failed,
}

public sealed record PackageRemoval(CleanupCandidate Candidate, PackageRemovalResult Result, string? Message);

/// <param name="RestartWindows">A device that was not connected was uninstalled, and Windows has to restart to finish that.</param>
public sealed record CleanupOutcome(
    IReadOnlyList<PackageRemoval> Removals,
    UpdateStop Stop,
    RestorePointResult? RestorePointResult = null,
    string? RestorePointError = null,
    bool RestartWindows = false);

/// <summary>
/// The Windows calls of removing one package. WHY not called directly: uninstalling a device that is not connected
/// can't be undone, so the order of the checks around it is pinned by tests that run without Windows.
/// </summary>
internal sealed record CleanupCalls(
    Func<(IReadOnlyList<Device> Present, IReadOnlyList<Device> NotPresent)> ScanWithNotPresent,
    Func<string, DeviceActionResult> UninstallNotPresent,
    Func<string, (bool Removed, string? Error)> Remove)
{
    public static readonly CleanupCalls Windows = new(
        DeviceScanner.ScanWithNotPresent,
        DeviceActions.UninstallNotPresent,
        name => (DriverStore.Remove(name, out string? error), error));
}

/// <summary>
/// Finds and removes old third-party driver packages from the driver store. Finding is a local read (no network,
/// no admin rights). Removing needs an elevated process, <see cref="RestorePoint.InitializeComSecurity"/> called
/// before any COM use, and the <see cref="RunLock"/> held by the caller: a package must not be removed while a run
/// installs drivers. No history entry: a removed package has nothing to roll back to.
/// </summary>
public static class StoreCleaner
{
    /// <summary>Reads the store and every device Windows knows (connected or not) and lists what may go.</summary>
    public static CleanupList Find()
    {
        var platform = TargetPlatform.FromSystemInfo(SystemInfoReader.Read())
            ?? throw new PlatformNotSupportedException("This Windows architecture is not supported.");
        var packages = DriverStore.ReadPackages(out var unread);
        var (present, notPresent) = DeviceScanner.ScanWithNotPresent();
        return new CleanupList(StoreCleanup.Find(packages, present, notPresent, platform), unread, packages.Count);
    }

    /// <summary>
    /// Removes the chosen packages, one by one, after one restore point. Each one is checked against a fresh read
    /// first (the list may be minutes old); for a package used only by devices that are not connected, those devices
    /// are uninstalled first. Cancelling stops before the next package.
    /// </summary>
    public static async Task<CleanupOutcome> RemoveAsync(IReadOnlyList<CleanupCandidate> chosen, UpdateOptions options, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        ArgumentNullException.ThrowIfNull(options);
        if (chosen.Count == 0)
        {
            return new CleanupOutcome([], UpdateStop.Completed);
        }

        // WHY not ct here: Task.Run throws when the token is already cancelled; a cancel before anything changed is
        // the Cancelled result, not an exception.
        var fresh = await Task.Run(Find, CancellationToken.None).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            return new CleanupOutcome([], UpdateStop.Cancelled);
        }

        var removals = new List<PackageRemoval>();
        var still = new List<(CleanupCandidate Chosen, CleanupCandidate Now)>();
        foreach (var candidate in chosen)
        {
            if (fresh.Candidates.FirstOrDefault(c => c.SameAs(candidate)) is { } now)
            {
                still.Add((candidate, now));
            }
            else
            {
                removals.Add(new PackageRemoval(candidate, PackageRemovalResult.Changed, "the package or its devices changed since the list was read."));
            }
        }

        if (still.Count == 0)
        {
            return new CleanupOutcome(removals, UpdateStop.Completed);
        }

        // WHY Task.CompletedTask: unlike an update, nothing is downloaded first, so the question about a System
        // Restore that is off may come at once.
        var restore = RunRestorePoint.BeginAsync(options, "remove old driver packages", Task.CompletedTask, progress, ct);
        bool restart = false;
        var stop = UpdateStop.Completed;
        try
        {
            var step = await restore.ConfigureAwait(false);
            if (step.Stop is { } stopped)
            {
                return new CleanupOutcome(removals, stopped, step.Result, step.Error);
            }

            foreach (var (candidate, now) in still)
            {
                if (ct.IsCancellationRequested)
                {
                    stop = UpdateStop.Cancelled;
                    break;
                }

                progress?.Report(new PackageRemovalStarted(candidate));
                var (removal, needsRestart) = await Task.Run(() => RemoveOne(now, CleanupCalls.Windows), CancellationToken.None).ConfigureAwait(false);
                removals.Add(removal with { Candidate = candidate });
                restart |= needsRestart;
            }
        }
        finally
        {
            if (!await RunRestorePoint.EndAsync(restore).ConfigureAwait(false))
            {
                progress?.Report(new RestorePointNotClosed());
            }
        }

        return new CleanupOutcome(removals, stop, RestartWindows: restart);
    }

    /// <summary>Removes one package that is still a candidate. Never throws for Windows errors: they become the result.</summary>
    internal static (PackageRemoval Removal, bool RestartWindows) RemoveOne(CleanupCandidate candidate, CleanupCalls calls)
    {
        string name = candidate.Package.PublishedName;
        bool restart = false;

        // The devices that are not connected and are uninstalled with the package: they don't count as users.
        var listed = candidate.NotConnectedDevices.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            // WHY before uninstalling anything: uninstalling a device can't be undone, so a package that is kept
            // after all must not cost the user its devices that are not connected (e.g. the same model was plugged
            // into another port while the restore point was being made, or one of the listed devices is back).
            if (DeviceUsing(calls, candidate.Package, listed) is { } user)
            {
                return (new PackageRemoval(candidate, PackageRemovalResult.InUse, user.DisplayName), restart);
            }

            var done = new List<string>();
            foreach (var device in candidate.NotConnectedDevices)
            {
                var uninstalled = calls.UninstallNotPresent(device.InstanceId);
                if (!uninstalled.Succeeded)
                {
                    // WHY name the ones already uninstalled: that can't be undone, and the package stays, so the user
                    // must know those devices are gone (they get their driver again when plugged in).
                    string already = done.Count > 0 ? $" Already uninstalled: {string.Join(", ", done)}." : "";
                    return (new PackageRemoval(candidate, PackageRemovalResult.Failed, $"the device that is not connected ({device.DisplayName}) could not be uninstalled: {uninstalled.Error}{already}"), restart);
                }

                done.Add(device.DisplayName);
                restart |= uninstalled.RebootRequired;
            }

            // WHY check again right before the call: SetupUninstallOEMInfW without SUOI_FORCEDELETE is documented to
            // keep an INF that a device was installed with, but on Windows 11 it removed a package while its present
            // device used it, and uninstalled that device too. So nothing may rely on Windows refusing: a device that
            // appeared or changed since the list was read keeps its package. The devices just uninstalled are left
            // out: when Windows needs a restart to finish, they can still be listed until then.
            if (DeviceUsing(calls, candidate.Package, listed) is { } lateUser)
            {
                return (new PackageRemoval(candidate, PackageRemovalResult.InUse, lateUser.DisplayName), restart);
            }

            var (removed, error) = calls.Remove(name);
            if (removed)
            {
                return (new PackageRemoval(candidate, PackageRemovalResult.Removed, null), restart);
            }

            return DeviceUsing(calls, candidate.Package, listed) is { } stillUser
                ? (new PackageRemoval(candidate, PackageRemovalResult.InUse, stillUser.DisplayName), restart)
                : (new PackageRemoval(candidate, PackageRemovalResult.Failed, error ?? "Windows kept the package."), restart);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            return (new PackageRemoval(candidate, PackageRemovalResult.Failed, ex.Message), restart);
        }
    }

    /// <summary>
    /// A device whose driver was installed from this package, or that has it applied as an extension INF, or could
    /// (<see cref="StoreCleanup.MayUse"/>), or null: any connected one, and any that is not connected except <paramref name="uninstalledWithIt"/> (a listed
    /// device that is connected again counts).
    /// </summary>
    private static Device? DeviceUsing(CleanupCalls calls, StorePackage package, HashSet<string> uninstalledWithIt)
    {
        var (present, notPresent) = calls.ScanWithNotPresent();
        return present
            .Concat(notPresent.Where(d => !uninstalledWithIt.Contains(d.InstanceId)))
            .FirstOrDefault(d => StoreCleanup.MayUse(d, package));
    }
}

/// <summary>A package is being removed.</summary>
public sealed record PackageRemovalStarted(CleanupCandidate Candidate) : UpdateEvent;
