using Dydus.Core.Backup;
using Dydus.Core.Inf;
using Dydus.Engine;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Cli;

/// <summary>
/// <c>dydus backup save|restore &lt;folder&gt;</c>: the PC's own drivers for a Windows reinstall (see
/// <see cref="ReinstallBackup"/>). The app's Tools tab is the main way to do this; these are thin.
/// </summary>
internal static class BackupCommand
{
    public static async Task<int> RunAsync(string[] options)
    {
        if (options is not [var action, var picked, .. var rest] || action is not ("save" or "restore") || picked.Length == 0)
        {
            Console.Error.WriteLine("Usage: dydus backup save|restore <folder>. Run 'dydus --help' for the options.");
            return 1;
        }

        var deviceIds = new List<string>();
        bool notConnected = false, yes = false, skipRestorePoint = false, json = false, verbose = false;
        for (int i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case "--not-connected" when action == "save":
                    notConnected = true;
                    break;
                case "--device" when action == "restore" && i + 1 < rest.Length:
                    deviceIds.Add(rest[++i]);
                    break;
                case "--yes" when action == "restore":
                    yes = true;
                    break;
                case "--skip-restore-point" when action == "restore":
                    skipRestorePoint = true;
                    break;
                case "--json" when action == "restore":
                    json = true;
                    break;
                case "--verbose" when action == "restore":
                    verbose = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option: {rest[i]}. Run 'dydus --help' for usage.");
                    return 1;
            }
        }

        if (!Elevation.IsElevated())
        {
            Console.Error.WriteLine($"Error: 'dydus backup {action}' needs an administrator terminal (Run as administrator).");
            return 4;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        try
        {
            return action == "save"
                ? await SaveAsync(picked, notConnected, cancel.Token).ConfigureAwait(false)
                : await RestoreAsync(picked, new UpdateCommand.RunOptions(deviceIds.Count > 0 ? deviceIds : null, yes, skipRestorePoint, json, CheckCommand.Log(verbose)), cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
    }

    private static async Task<int> SaveAsync(string picked, bool notConnected, CancellationToken ct)
    {
        // WHY the run lock: an update or a cleanup meanwhile would change the driver store the drivers are read from.
        using var runLock = RunLock.TryTake();
        if (runLock is null)
        {
            Console.Error.WriteLine(UpdateCommand.LockHeldMessage);
            return 2;
        }

        var system = SystemInfoReader.Read();
        if (TargetPlatform.FromSystemInfo(system) is not { } platform)
        {
            Console.Error.WriteLine($"Error: unsupported architecture '{system.Architecture}'.");
            return 2;
        }

        var list = ReinstallBackup.Find(platform);
        foreach (var unread in list.Unread)
        {
            Console.Error.WriteLine($"Warning: {unread.PublishedName} could not be read, so it is not in the backup: {unread.Error}");
        }

        foreach (var omission in list.Choice.Omissions)
        {
            Console.Error.WriteLine(LogLines.LeftOut(omission));
        }

        List<BackupItem> chosen = [.. list.Choice.Items.Where(i => notConnected || i.Connected)];
        int hidden = list.Choice.Items.Count - chosen.Count;
        if (hidden > 0)
        {
            Console.WriteLine($"{hidden} driver(s) only for devices that are not connected are left out: add --not-connected to save them too.");
        }

        if (chosen.Count == 0)
        {
            Console.WriteLine(list.Unread.Count > 0
                ? "No drivers to save among the packages that could be read."
                : "No drivers to save: this PC's devices use the drivers that come with Windows, or only graphics card and printer drivers.");
            return list.Unread.Count > 0 ? 3 : 0;
        }

        BackupSaveOutcome outcome;
        try
        {
            outcome = await ReinstallBackup.SaveAsync(picked, chosen, ReinstallBackup.EnglishReadme, system, platform, new SyncProgress<UpdateEvent>(Print), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or PackageVerificationException)
        {
            Console.Error.WriteLine($"Error: the drivers could not be saved in {picked}: {ex.Message}");
            return 3;
        }

        if (outcome.Cancelled)
        {
            Console.Error.WriteLine("Cancelled. The unfinished backup folder was removed.");
            return 130;
        }

        int saved = outcome.Entries.Count(e => e.Saved is not null);
        Console.WriteLine();
        if (outcome.Folder is not { } folder)
        {
            Console.WriteLine("None of the drivers could be saved.");
            return 3;
        }

        Console.WriteLine($"{saved} of {chosen.Count} driver(s) saved to {folder}.");
        if (ReinstallBackup.IsOnWindowsDrive(folder))
        {
            Console.WriteLine("This is the Windows drive, and a reinstall can erase it: copy the folder to a USB stick or another drive.");
        }

        if (outcome.NetworkFolder is { } network)
        {
            Console.WriteLine($"If Windows setup finds no network, choose \"Install driver\" there and open {network}.");
        }

        Console.WriteLine("Next, after the reinstall: dydus backup restore <the same folder>");
        return saved == chosen.Count && list.Unread.Count == 0 && outcome.Entries.All(e => e.AddonProblems.Count == 0) ? 0 : 3;
    }

    private static async Task<int> RestoreAsync(string picked, UpdateCommand.RunOptions options, CancellationToken ct)
    {
        IReadOnlyList<string> folders;
        try
        {
            folders = ReinstallBackup.FindFolders(picked);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Error: the folder {picked} can't be read: {ex.Message}");
            return 2;
        }

        if (folders is not [var folder, ..])
        {
            Console.Error.WriteLine($"Error: there is no driver backup in {picked}.");
            return 2;
        }

        return await UpdateCommand.InstallFromFolderAsync(
            folder,
            options,
            (dump, platform, history) =>
            {
                var backup = ReinstallBackup.Check(folder, dump.Devices, platform);
                Console.Error.WriteLine($"Driver backup {folder} of {backup.Manifest.PcModel ?? "an unnamed PC"}, saved {backup.Manifest.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}, {backup.Manifest.Packages.Count} driver(s).");
                if (folders.Count > 1)
                {
                    Console.Error.WriteLine($"Note: this is the newest of {folders.Count} backups there; name an older one's own folder to use it.");
                }

                foreach (var bad in backup.Unusable)
                {
                    Console.Error.WriteLine($"Warning: can't be used: {bad.Package.DeviceName} ({bad.Package.Folder}): {bad.Reason}");
                }

                foreach (var bad in backup.UnusableAddons)
                {
                    Console.Error.WriteLine($"Warning: the add-on {bad.Addon.Inf} ({bad.Addon.Folder}) can't be used: {bad.Reason}");
                }

                return (backup.Run, null, (plan, _, updateOptions, events) => Updater.RunAsync(plan, backup, platform, history, updateOptions, events, options.Log, ct));
            },
            ct).ConfigureAwait(false);
    }

    private static void Print(UpdateEvent e)
    {
        if (e is BackupChecking or BackupCopying or BackupEntryDone or BackupReadingBack { Index: 0 })
        {
            Console.Error.WriteLine(LogLines.Event(e));
        }
    }
}
