using System.Globalization;
using Dydus.Core.DriverPackages;
using Dydus.Engine;
using Dydus.Windows;

namespace Dydus.Cli;

/// <summary><c>dydus cleanup [--not-connected] [--extensions] [--this-pc]</c> lists old driver packages; with <c>--remove</c> it removes them.</summary>
internal static class CleanupCommand
{
    public static async Task<int> RunAsync(string[] options)
    {
        bool remove = false, notConnected = false, extensions = false, thisPc = false, yes = false, skipRestorePoint = false;
        foreach (string option in options)
        {
            switch (option)
            {
                case "--remove":
                    remove = true;
                    break;
                case "--not-connected":
                    notConnected = true;
                    break;
                case "--extensions":
                    extensions = true;
                    break;
                case "--this-pc":
                    thisPc = true;
                    break;
                case "--yes":
                    yes = true;
                    break;
                case "--skip-restore-point":
                    skipRestorePoint = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option: {option}. Run 'dydus --help' for usage.");
                    return 1;
            }
        }

        if (!remove && (yes || skipRestorePoint))
        {
            Console.Error.WriteLine("--yes and --skip-restore-point only go with --remove.");
            return 1;
        }

        if (remove && !Elevation.IsElevated())
        {
            Console.Error.WriteLine("Error: 'dydus cleanup --remove' changes the driver store and needs an administrator terminal (Run as administrator).");
            return 4;
        }

        // WHY first: COM security can only be set before anything in the process uses COM. System Restore needs it.
        if (remove && !RestorePoint.InitializeComSecurity())
        {
            Console.Error.WriteLine("Warning: COM security was already set; creating a restore point may fail.");
        }

        // WHY the lock already for the list: the list must be the one the removal checks, not one read while an
        // update was installing packages.
        using var runLock = remove ? RunLock.TryTake() : null;
        if (remove && runLock is null)
        {
            Console.Error.WriteLine(UpdateCommand.LockHeldMessage);
            return 2;
        }

        var list = StoreCleaner.Find();
        var shown = list.Candidates
            .Where(c => (extensions || !c.IsExtension) && c.Reason switch
            {
                CleanupReason.NotConnectedOnly => notConnected,
                CleanupReason.OlderForThisPc => thisPc,
                _ => true,
            })
            .ToList();
        int hiddenNotConnected = notConnected ? 0 : list.Candidates.Count(c => c.Reason == CleanupReason.NotConnectedOnly);
        int hiddenExtensions = extensions ? 0 : list.Candidates.Count(c => c.IsExtension && c.Reason == CleanupReason.OlderVersion);
        int hiddenThisPc = thisPc ? 0 : list.Candidates.Count(c => c.Reason == CleanupReason.OlderForThisPc);
        Print(list, shown, hiddenNotConnected, hiddenExtensions, hiddenThisPc);
        if (!remove || shown.Count == 0)
        {
            if (!remove && shown.Count > 0)
            {
                string again = string.Concat(notConnected ? " --not-connected" : "", extensions ? " --extensions" : "", thisPc ? " --this-pc" : "");
                Console.WriteLine($"Remove them with 'dydus cleanup --remove{again}' in an administrator terminal.");
            }

            return 0;
        }

        Console.WriteLine();
        Console.WriteLine($"Remove these {shown.Count} packages ({Size(StoreCleanup.TotalSize(shown))})?");
        Console.WriteLine("Device Manager's \"Roll back driver\" can't go back to a removed version. Drivers DYDUŚ replaced stay in its own backup.");
        if (shown.Any(c => c.Reason == CleanupReason.NotConnectedOnly))
        {
            Console.WriteLine("Devices that are not connected are uninstalled first; when connected again, Windows installs the best driver it then has.");
        }

        if (!yes && !HistoryCommands.Confirm())
        {
            Console.WriteLine("Nothing changed.");
            return 0;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        var events = new SyncProgress<UpdateEvent>(PrintProgress);
        var outcome = await StoreCleaner.RemoveAsync(shown, new UpdateOptions(skipRestorePoint), events, cancel.Token).ConfigureAwait(false);
        if (outcome.Stop == UpdateStop.NoRestorePoint)
        {
            Console.Error.WriteLine(outcome.RestorePointResult is RestorePointResult.Disabled or RestorePointResult.DisabledByPolicy
                ? $"Error: {outcome.RestorePointError}, so no restore point can be created. Nothing was removed. Turn System Restore on, or run again with --skip-restore-point."
                : $"Error: could not create a restore point ({outcome.RestorePointError}). Nothing was removed. Run again with --skip-restore-point to remove without one.");
            return 3;
        }

        foreach (var removal in outcome.Removals)
        {
            Console.WriteLine(LogLines.Removal(removal));
        }

        var removed = outcome.Removals.Where(r => r.Result == PackageRemovalResult.Removed).Select(r => r.Candidate).ToList();
        Console.WriteLine($"Removed {removed.Count} of {shown.Count} packages, {Size(StoreCleanup.TotalSize(removed))} freed.");
        if (outcome.RestartWindows)
        {
            Console.WriteLine("Restart Windows to finish uninstalling the devices that were not connected.");
        }

        if (outcome.Stop == UpdateStop.Cancelled)
        {
            Console.Error.WriteLine("Cancelled. Nothing more will be removed.");
            return 130;
        }

        return ExitCodes.With(outcome.Removals.All(r => r.Result == PackageRemovalResult.Removed) ? 0 : 3, outcome.RestartWindows);
    }

    private static void Print(CleanupList list, List<CleanupCandidate> shown, int hiddenNotConnected, int hiddenExtensions, int hiddenThisPc)
    {
        foreach (var unread in list.Unread)
        {
            Console.Error.WriteLine($"Warning: {unread.PublishedName} could not be read: {unread.Error}");
        }

        if (shown.Count == 0)
        {
            Console.WriteLine($"No old driver packages among the {list.PackageCount} third-party packages in the driver store.");
        }

        foreach (var candidate in shown)
        {
            var package = candidate.Package;
            var inf = package.Inf;
            string date = inf.DriverDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
            Console.WriteLine($"{package.PublishedName}  {package.OriginalName}  {inf.Provider}  {inf.Class}  {inf.DriverVersion}  {date}  {(package.Size is { } size ? Size(size) : "size unknown")}");
            Console.WriteLine("    " + candidate.Reason switch
            {
                CleanupReason.OlderVersion => $"older version, {candidate.Newer!.Inf.DriverVersion} is in the driver store ({candidate.Newer.PublishedName})",
                CleanupReason.OlderForThisPc => $"older version, {candidate.Newer!.Inf.DriverVersion} is in the driver store ({candidate.Newer.PublishedName}) and supports less hardware, but everything this PC has had",
                _ => $"only for a device that is not connected: {string.Join(", ", candidate.NotConnectedNames().Select(d => d.Last is { } last ? $"{d.Name} (last connected {last.ToLocalTime():yyyy-MM-dd})" : d.Name))}",
            } + (candidate.IsExtension ? "; extension package, no device names it as applied (an undocumented Windows record)" : ""));
        }

        if (shown.Count > 0)
        {
            Console.WriteLine($"{shown.Count} packages, {Size(StoreCleanup.TotalSize(shown))}.");
        }

        if (hiddenNotConnected > 0)
        {
            Console.WriteLine($"{hiddenNotConnected} more only for devices that are not connected: add --not-connected to list them.");
        }

        if (hiddenThisPc > 0)
        {
            Console.WriteLine($"{hiddenThisPc} older packages with hardware the newer version leaves out, none of which this PC has had: add --this-pc to list them.");
        }

        if (hiddenExtensions > 0)
        {
            Console.WriteLine($"{hiddenExtensions} older extension packages: add --extensions to list them (no device names them as applied, but that Windows record is undocumented).");
        }
    }

    private static void PrintProgress(UpdateEvent e)
    {
        switch (e)
        {
            case RestorePointStarted or RestorePointReused or RestorePointNotClosed or PackageRemovalStarted:
                Console.Error.WriteLine(LogLines.Event(e));
                break;
        }
    }

    private static string Size(long bytes) => StoreCleanup.FormatSize(bytes, CultureInfo.InvariantCulture);
}
