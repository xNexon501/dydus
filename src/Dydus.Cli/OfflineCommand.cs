using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Offline;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Windows;

namespace Dydus.Cli;

/// <summary>
/// <c>dydus offline save|download|install &lt;folder&gt;</c>: drivers for a PC without internet, through a folder on a
/// USB stick (see <see cref="OfflineDrivers"/>). The app's Tools tab is the main way to do this; these are thin.
/// </summary>
internal static class OfflineCommand
{
    public static async Task<int> RunAsync(string[] options)
    {
        if (options is not [var action, var picked, .. var rest] || action is not ("save" or "download" or "install"))
        {
            Console.Error.WriteLine("Usage: dydus offline save|download|install <folder>. Run 'dydus --help' for the options.");
            return 1;
        }

        bool yes = false, skipRestorePoint = false, json = false, verbose = false, networkOnly = false;
        foreach (string option in rest)
        {
            switch (option)
            {
                case "--yes" when action != "save":
                    yes = true;
                    break;
                case "--verbose" when action != "save":
                    verbose = true;
                    break;
                case "--network-only" when action == "download":
                    networkOnly = true;
                    break;
                case "--skip-restore-point" when action == "install":
                    skipRestorePoint = true;
                    break;
                case "--json" when action == "install":
                    json = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option: {option}. Run 'dydus --help' for usage.");
                    return 1;
            }
        }

        string folder = OfflineDrivers.Resolve(picked);
        if (action == "save")
        {
            return Save(folder);
        }

        if (!Elevation.IsElevated())
        {
            Console.Error.WriteLine($"Error: 'dydus offline {action}' needs an administrator terminal (Run as administrator).");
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
            return action == "download"
                ? await DownloadAsync(folder, networkOnly, yes, CheckCommand.Log(verbose), cancel.Token).ConfigureAwait(false)
                : await InstallAsync(folder, new UpdateCommand.RunOptions(null, yes, skipRestorePoint, json, CheckCommand.Log(verbose)), cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
    }

    private static int Save(string folder)
    {
        try
        {
            var list = OfflineDrivers.SaveList(folder, OfflineDrivers.EnglishReadme);
            Console.WriteLine($"Saved the list of {list.Devices.Count} devices to {folder}.");
            Console.WriteLine("Next, on a PC with internet: dydus offline download <the same folder>");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Error: the list could not be saved to {folder}: {ex.Message}");
            return 2;
        }
    }

    private static async Task<int> DownloadAsync(string folder, bool networkOnly, bool yes, Action<string>? log, CancellationToken ct)
    {
        HardwareDump list;
        try
        {
            list = OfflineDrivers.ReadList(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine($"Error: no device list can be read in {folder}: {ex.Message}");
            return 2;
        }

        if (TargetPlatform.FromSystemInfo(list.System) is not { } platform)
        {
            Console.Error.WriteLine($"Error: unsupported architecture '{list.System.Architecture}'.");
            return 2;
        }

        Console.Error.WriteLine($"Device list of {list.System.SystemManufacturer} {list.System.SystemProductName}, saved {list.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}.");
        var check = await CheckCommand.CheckAsync(list, platform, fromDump: true, history: null, log, ct).ConfigureAwait(false);
        bool incomplete = UpdateCommand.PrintCheckGaps(check, cardsToo: true);
        List<GpuCheck> cards = [];
        if (!networkOnly)
        {
            Console.Error.WriteLine("Asking the graphics card makers...");
            var all = await GpuChecker.CheckListAsync(list, new GpuChannels(), log, ct).ConfigureAwait(false);
            if (GpuChecker.NeedsNewList(list))
            {
                Console.Error.WriteLine("Note: the list was saved with an older DYDUŚ, which does not say enough about the graphics card. Save it again to get its driver too.");
                incomplete = true;
            }

            foreach (var failed in all.Where(c => c.Error is not null))
            {
                Console.Error.WriteLine($"Note: no answer about {failed.Gpu.Device.DisplayName}: {failed.Error}");
                incomplete = true;
            }

            cards = UpdateCommand.TogetherOnly([.. all.Where(c => c.HasUpdate)], check);
        }

        var network = networkOnly
            ? check.Results.Where(r => NetworkAdapters.IsNetworkAdapter(r.Device)).Select(r => r.Device.InstanceId).ToList()
            : null;

        // WHY the default settings: this PC's ignore list names this PC's devices, not the other PC's.
        var plan = UpdatePlanner.Plan(check, list.Devices, network, AppSettings.Default);
        if (plan.Items.Count + cards.Count == 0)
        {
            Console.WriteLine(incomplete ? "Nothing to download among the devices that could be checked." : "Nothing to download.");
            return incomplete ? 3 : 0;
        }

        Console.WriteLine("Will download and verify, then save to the folder:");
        foreach (var item in plan.Items)
        {
            string label = NetworkAdapters.IsNetworkAdapter(item.Device) ? " [network]" : "";
            Console.WriteLine($" {item.Device.DisplayName}{label}: {item.Device.Driver?.Version ?? "no driver"} -> {item.Best!.Candidate.Version} ({item.Best.Candidate.Source}){(item.ReplacesGeneric ? $", {LogLines.MakersDriver}" : "")}");
        }

        foreach (var card in cards)
        {
            Console.WriteLine($" {LogLines.Planned(card)}");
        }

        Console.WriteLine();
        if (!yes && !UpdateCommand.Confirm($"Download {plan.Items.Count + cards.Count} driver package(s)?"))
        {
            Console.WriteLine("Nothing downloaded.");
            return 0;
        }

        OfflineDownloadOutcome outcome;
        try
        {
            outcome = await OfflineDrivers.DownloadAsync(folder, list, plan.Items, cards, platform, new UpdateOptions().MaxParallelDownloads, new SyncProgress<UpdateEvent>(Print), log, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 2;
        }

        int saved = outcome.Entries.Count(e => e.Result is OfflineSaveResult.Saved or OfflineSaveResult.AlreadyInFolder);
        Console.WriteLine();
        Console.WriteLine($"{saved} of {outcome.Entries.Count} package(s) are in {folder}.");
        if (saved > 0)
        {
            Console.WriteLine("Next, on the PC without internet: dydus offline install <the same folder>");
        }

        return outcome.Cancelled ? 130 : outcome.Entries.All(e => e.Result is OfflineSaveResult.Saved or OfflineSaveResult.AlreadyInFolder or OfflineSaveResult.NotAnUpdate) && !incomplete ? 0 : 3;
    }

    private static Task<int> InstallAsync(string folder, UpdateCommand.RunOptions options, CancellationToken ct) =>
        UpdateCommand.InstallFromFolderAsync(
            folder,
            options,
            (dump, platform, history) =>
            {
                var offline = OfflineDrivers.Check(folder, dump.Devices, platform, history.Current);
                Console.Error.WriteLine("Note: without internet the certificates' revocation can't be checked here; the PC that downloaded the packages checked it.");
                return (offline.Run, offline.Cards, (plan, cards, updateOptions, events) => Updater.RunAsync(plan, cards, offline, platform, history, updateOptions, events, options.Log, ct));
            },
            ct);

    private static void Print(UpdateEvent e)
    {
        switch (e)
        {
            case CatalogBusyWait q:
                Console.Error.WriteLine($"[{q.Index + 1}] {UpdateCommand.CatalogWaitText(q.Wait)}");
                break;
            case DownloadStarted or DownloadFinished or PackageVerified or SaveStarted or PackageSaved or PackageNotSaved or WorkFolderNotDeleted:
                Console.Error.WriteLine(LogLines.Event(e));
                break;
        }
    }
}
