using Dydus.Core;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Sources;
using Dydus.Sources.Download;
using Dydus.Sources.Oem;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Cli;

/// <summary>
/// <c>dydus update</c>: check, show the plan, ask, then download and verify every package, create one restore
/// point, and install one package at a time (backup first, history entry after each). Needs an elevated process.
/// </summary>
internal static class UpdateCommand
{
    public const string LockHeldMessage = "Error: another 'dydus update' or 'dydus rollback' is running.";

    /// <summary>
    /// False, after saying why, when the PC runs on battery with too little charge for an install; on battery with more
    /// a warning only. WHY: a laptop that turns off during a driver install can be left without a working driver.
    /// </summary>
    internal static bool BatteryAllows()
    {
        var (advice, percent) = PowerInfo.Battery();
        if (advice == BatteryAdvice.TooLow)
        {
            Console.Error.WriteLine($"Error: the battery is at {percent ?? 0} %. Plug in the charger and run it again.");
            return false;
        }

        if (advice == BatteryAdvice.OnBattery)
        {
            Console.Error.WriteLine("Warning: this PC runs on battery. Plug in the charger: if it turns off during the install, a device can be left without a working driver.");
        }

        return true;
    }

    /// <param name="acerPack"><c>dydus acer</c>: the offers come from Acer's driver pack for this model instead of the check.</param>
    public static async Task<int> RunAsync(string[] options, bool acerPack = false)
    {
        string command = acerPack ? "acer" : "update";
        var deviceIds = new List<string>();
        bool yes = false, skipRestorePoint = false, json = false, verbose = false, onlyMissing = false;
        for (int i = 0; i < options.Length; i++)
        {
            switch (options[i])
            {
                case "--device" when i + 1 < options.Length:
                    deviceIds.Add(options[++i]);
                    break;
                case "--yes":
                    yes = true;
                    break;
                case "--skip-restore-point":
                    skipRestorePoint = true;
                    break;
                case "--json":
                    json = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                case "--missing":
                    onlyMissing = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option: {options[i]}. Run 'dydus --help' for usage.");
                    return 1;
            }
        }

        if (onlyMissing && deviceIds.Count > 0)
        {
            Console.Error.WriteLine("Use either --missing or --device, not both.");
            return 1;
        }

        if (!Elevation.IsElevated())
        {
            Console.Error.WriteLine($"Error: 'dydus {command}' installs drivers and needs an administrator terminal (Run as administrator).");
            return 4;
        }

        // WHY first: COM security can only be set before anything in the process uses COM, and the Windows
        // Update search below does. System Restore needs it.
        if (!RestorePoint.InitializeComSecurity())
        {
            Console.Error.WriteLine("Warning: COM security was already set; creating a restore point may fail.");
        }

        if (!BatteryAllows())
        {
            return 2;
        }

        using var runLock = RunLock.TryTake();
        if (runLock is null)
        {
            Console.Error.WriteLine(LockHeldMessage);
            return 2;
        }

        // WHY before the check: a history file that can't be read must stop the run before anything is downloaded.
        if (HistoryCommands.OpenHistory() is not { } history)
        {
            return 2;
        }

        // WHY stop instead of using the defaults: they would install what the user chose to ignore.
        var settings = SettingsFile.Load(out string? settingsError);
        if (settingsError is not null)
        {
            Console.Error.WriteLine($"Error: the settings could not be read: {settingsError}");
            return 2;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        try
        {
            var run = new RunOptions(deviceIds.Count > 0 ? deviceIds : null, yes, skipRestorePoint, json, CheckCommand.Log(verbose), onlyMissing);
            return acerPack
                ? await AcerAsync(run, history, settings, cancel.Token).ConfigureAwait(false)
                : await UpdateAsync(run, history, settings, cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Cancelled. Nothing more will be installed.");
            return 130;
        }
    }

    internal sealed record RunOptions(IReadOnlyCollection<string>? DeviceIds, bool Yes, bool SkipRestorePoint, bool Json, Action<string>? Log, bool OnlyMissing = false);

    private static async Task<int> UpdateAsync(RunOptions options, HistoryFile history, AppSettings settings, CancellationToken ct)
    {
        var dump = UpdateChecker.TakeDump();
        if (TargetPlatform.FromSystemInfo(dump.System) is not { } platform)
        {
            Console.Error.WriteLine($"Error: unsupported architecture '{dump.System.Architecture}'.");
            return 2;
        }

        var check = await CheckCommand.CheckAsync(dump, platform, fromDump: false, history.Current, options.Log, ct).ConfigureAwait(false);
        return await PlanAndInstallAsync(check, dump, platform, options, history, settings, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// <c>dydus acer</c>: Acer's driver pack for this model instead of the check. The pack is downloaded and
    /// checked first, then the same plan, question and install as <c>update</c>, from the unpacked pack.
    /// </summary>
    private static async Task<int> AcerAsync(RunOptions options, HistoryFile history, AppSettings settings, CancellationToken ct)
    {
        var dump = UpdateChecker.TakeDump();
        if (TargetPlatform.FromSystemInfo(dump.System) is not { } platform)
        {
            Console.Error.WriteLine($"Error: unsupported architecture '{dump.System.Architecture}'.");
            return 2;
        }

        AcerPack? found;
        try
        {
            found = await AcerPacks.FindAsync(dump.System, platform, options.Log, ct).ConfigureAwait(false);
        }
        catch (SourceException ex)
        {
            Console.Error.WriteLine($"Error: Acer's catalog could not be read: {ex.Message}");
            return 3;
        }

        if (found is null)
        {
            Console.WriteLine(OemMachine.From(dump.System)?.Vendor == OemVendor.Acer
                ? $"Acer lists no driver pack for this model ({dump.System.SystemProductName}) on this Windows version."
                : "This PC is not an Acer model, so there is no Acer driver pack for it.");
            return 0;
        }

        Console.Error.WriteLine($"Acer's driver pack for the {found.Model}: {found.FileName}, {found.Date:yyyy-MM-dd}, made for Windows {found.Release}.");
        AcerPackCheck pack;
        try
        {
            pack = await AcerPacks.CheckAsync(found, dump, platform, history.Current, new SyncProgress<AcerPackEvent>(AcerProgress()), options.Log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PackageDownloadException or PackageVerificationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Error: Acer's driver pack can't be used: {ex.Message}");
            return 3;
        }

        try
        {
            return await PlanAndInstallAsync(
                pack.Run, dump, platform, options, history, settings, ct,
                (plan, _, updateOptions, events) => Updater.RunAsync(plan, pack, platform, history, updateOptions, events, options.Log, ct)).ConfigureAwait(false);
        }
        finally
        {
            pack.Dispose();
            if (pack.DeleteError is { } error)
            {
                Console.Error.WriteLine($"Warning: could not delete {pack.WorkFolder}: {error}");
            }
        }
    }

    private static Action<AcerPackEvent> AcerProgress()
    {
        long shownTenth = -1;
        return e =>
        {
            switch (e)
            {
                case AcerPackDownloadProgressed d when d.Progress.TotalBytes is > 0 and { } total:
                    // One line per 10 %: the pack is about 2 GB.
                    long tenth = d.Progress.Bytes * 10 / total;
                    if (tenth != shownTenth)
                    {
                        shownTenth = tenth;
                        Console.Error.WriteLine($"Downloading the pack: {d.Progress.Bytes >> 20} of {total >> 20} MB");
                    }

                    break;
                case AcerPackReading:
                    Console.Error.WriteLine("Reading the drivers in the pack...");
                    break;
                case AcerPackUnpacking:
                    Console.Error.WriteLine("Unpacking the drivers that are newer...");
                    break;
            }
        };
    }

    /// <summary>The install of a chosen plan, when its packages are not simply downloaded.</summary>
    internal delegate Task<UpdateOutcome> Install(IReadOnlyList<DeviceUpdateCheck> plan, IReadOnlyList<CardPlan> cards, UpdateOptions options, IProgress<UpdateEvent> progress);

    /// <summary>
    /// The drivers of a folder the user named (<c>dydus offline install</c>, <c>dydus backup restore</c>) for this PC:
    /// the same plan, question and install as <c>update</c>. Nothing is downloaded.
    /// </summary>
    /// <param name="read">Reads the folder and compares it with this PC's devices and graphics cards (none when the folder never has drivers for them).</param>
    internal static async Task<int> InstallFromFolderAsync(
        string folder,
        RunOptions options,
        Func<HardwareDump, TargetPlatform, HistoryFile, (CheckRun Check, IReadOnlyList<GpuCheck>? Cards, Install Install)> read,
        CancellationToken ct)
    {
        if (!RestorePoint.InitializeComSecurity())
        {
            Console.Error.WriteLine("Warning: COM security was already set; creating a restore point may fail.");
        }

        if (!BatteryAllows())
        {
            return 2;
        }

        using var runLock = RunLock.TryTake();
        if (runLock is null)
        {
            Console.Error.WriteLine(LockHeldMessage);
            return 2;
        }

        if (HistoryCommands.OpenHistory() is not { } history)
        {
            return 2;
        }

        var settings = SettingsFile.Load(out string? settingsError);
        if (settingsError is not null)
        {
            Console.Error.WriteLine($"Error: the settings could not be read: {settingsError}");
            return 2;
        }

        var dump = UpdateChecker.TakeDump();
        if (TargetPlatform.FromSystemInfo(dump.System) is not { } platform)
        {
            Console.Error.WriteLine($"Error: unsupported architecture '{dump.System.Architecture}'.");
            return 2;
        }

        CheckRun check;
        IReadOnlyList<GpuCheck>? cards;
        Install install;
        try
        {
            (check, cards, install) = read(dump, platform, history);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine($"Error: the folder {folder} can't be used: {ex.Message}");
            return 2;
        }

        return await PlanAndInstallAsync(check, dump, platform, options, history, settings, ct, install, cards).ConfigureAwait(false);
    }

    /// <param name="install">Set when the packages come from Acer's pack or from a folder; null downloads them.</param>
    /// <param name="folderCards">The graphics cards compared with an offline folder; null when graphics cards are not part of this command.</param>
    internal static async Task<int> PlanAndInstallAsync(
        CheckRun check,
        HardwareDump dump,
        TargetPlatform platform,
        RunOptions options,
        HistoryFile history,
        AppSettings settings,
        CancellationToken ct,
        Install? install = null,
        IReadOnlyList<GpuCheck>? folderCards = null)
    {
        bool incomplete = PrintCheckGaps(check, cardsToo: folderCards is not null);
        var chosenCards = (folderCards ?? []).Where(c => c.HasUpdate && (options.DeviceIds is null || options.DeviceIds.Contains(c.Gpu.Device.InstanceId, StringComparer.OrdinalIgnoreCase)));
        IReadOnlyList<CardPlan> cards = [.. TogetherOnly([.. chosenCards], check).Select(c => new CardPlan(c, settings.OptionsFor(c.Gpu.Vendor)))];
        var plan = UpdatePlanner.Plan(check, dump.Devices, options.DeviceIds, settings, options.OnlyMissing);
        List<string> unknown = [.. plan.UnknownIds.Except(cards.Select(c => c.Check.Gpu.Device.InstanceId), StringComparer.OrdinalIgnoreCase)];
        foreach (string id in unknown)
        {
            Console.Error.WriteLine(
                check.Gpus.Any(g => string.Equals(g.Device.InstanceId, id, StringComparison.OrdinalIgnoreCase))
                    ? $"Warning: '{id}' is a graphics card. Graphics cards are updated only with their vendor's package: run 'dydus gpu update'."
                : check.GpuComponents.Any(d => string.Equals(d.InstanceId, id, StringComparison.OrdinalIgnoreCase))
                    ? $"Warning: '{id}' belongs to a graphics card's driver package and is not updated on its own."
                : $"Warning: no update for device '{id}'.");
        }

        foreach (var skipped in plan.Skipped)
        {
            Console.Error.WriteLine($"Skipped {skipped.Check.Device.DisplayName}: {skipped.Reason}.");
        }

        if (plan.Items.Count + cards.Count == 0)
        {
            PrintIgnored(plan.Ignored);
            Console.WriteLine(incomplete ? "Nothing to install among the devices that could be checked." : "Nothing to install.");
            return unknown.Count > 0 || plan.Skipped.Count > 0 ? 1 : incomplete ? 3 : 0;
        }

        PrintPlan(plan.Items, cards, folderCards ?? [], plan.ManualOnlyAvailable, options.DeviceIds is null);
        PrintIgnored(plan.Ignored);
        if (!options.Yes && !Confirm($"Install {plan.Items.Count + cards.Count} driver update(s)?"))
        {
            Console.WriteLine("Nothing installed.");
            return 0;
        }

        var updateOptions = new UpdateOptions(options.SkipRestorePoint);
        var run = new RunProgress(plan.Items, cards, downloads: install is null);
        var events = new SyncProgress<UpdateEvent>(e =>
        {
            // WHY a lock: downloads and checks report from their own threads.
            lock (run)
            {
                run.Add(e);
            }

            PrintProgress(e);
        });

        // WHY no look for more after named devices: the user asked for exactly those.
        var followUp = options.DeviceIds is null ? new FollowUp(check, dump, settings, options.OnlyMissing) : null;
        var outcome = install is null
            ? await Updater.RunAsync(plan.Items, [], followUp, platform, history, updateOptions, events, options.Log, ct).ConfigureAwait(false)
            : await install(plan.Items, cards, updateOptions, events).ConfigureAwait(false);
        Console.Error.WriteLine($"Time: {RunLog.Seconds(run.Read().Elapsed)} in total. {LogLines.Times(run.Times())}");
        switch (outcome.Stop)
        {
            case UpdateStop.NoRestorePoint:
                Console.Error.WriteLine(outcome.RestorePointResult is RestorePointResult.Disabled or RestorePointResult.DisabledByPolicy
                    ? $"Error: {outcome.RestorePointError}, so no restore point can be created. Nothing was installed. Turn System Restore on, or run again with --skip-restore-point."
                    : $"Error: could not create a restore point ({outcome.RestorePointError}). Nothing was installed. Run again with --skip-restore-point to install without one.");
                return Finish(outcome.Entries, options.Json, 3);
            case UpdateStop.Cancelled:
                Finish(outcome.Entries, options.Json, 130, outcome.RebootRequired);
                Console.Error.WriteLine("Cancelled. Nothing more will be installed.");
                return 130;
            default:
                return Finish(outcome.Entries, options.Json, outcome.AllSucceeded && !incomplete ? 0 : 3, outcome.RebootRequired);
        }
    }

    /// <summary>The cards that can go in with the others of a run (<see cref="GpuChecker.CanTickInScan"/>); says which ones can't.</summary>
    internal static List<GpuCheck> TogetherOnly(List<GpuCheck> cards, CheckRun check)
    {
        var apart = cards.Where(c => !GpuChecker.CanTickInScan(c, check.Gpus)).ToList();
        if (apart.Count > 0)
        {
            Console.Error.WriteLine($"Skipped {string.Join(", ", apart.Select(c => c.Gpu.Device.DisplayName))}: NVIDIA cards that need different drivers can't share a run. Install them one by one with 'dydus gpu update' when there is internet.");
        }

        return [.. cards.Except(apart)];
    }

    private static void PrintProgress(UpdateEvent e)
    {
        switch (e)
        {
            case CatalogBusyWait q:
                Console.Error.WriteLine($"[{q.Index + 1}] {CatalogWaitText(q.Wait)}");
                break;
            case DownloadStarted or DownloadFinished or CopyStarted or CopyFinished or PackageVerified or NotGoingIn or RestorePointStarted or RestorePointReused or RestorePointNotClosed or WaitingForDownloads or WaitingForDevices or AddonStaged or InstallStarted or GpuPackageExtracting or GpuInstallStarted or GpuPartSkipped or GpuOptionsStarted or GpuAppInstallStarted or GpuOptionNote or LookingForMore or LookingFailed or MoreFound or WindowsLogged or WorkFolderNotDeleted:
                Console.Error.WriteLine(LogLines.Event(e));
                break;
        }
    }

    /// <summary>The line for a wait until the Microsoft Update Catalog answers again (shared with `gpu update`).</summary>
    internal static string CatalogWaitText(TimeSpan wait) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Microsoft Update Catalog is busy, waiting {Math.Ceiling(wait.TotalSeconds):0} s (until {DateTime.Now.Add(wait):HH:mm:ss}; Ctrl+C stops)...");

    /// <summary>
    /// Tells what the check could not cover, so an empty or short plan doesn't read as "everything is up to date".
    /// True when something was left out.
    /// </summary>
    /// <param name="cardsToo">The command does graphics cards too, with their makers' packages.</param>
    internal static bool PrintCheckGaps(CheckRun check, bool cardsToo = false)
    {
        foreach (string note in check.Notes)
        {
            Console.Error.WriteLine($"Note: {note}");
        }

        if (check.Gpus.Count > 0 && !cardsToo)
        {
            Console.Error.WriteLine("Note: graphics cards are not part of 'update', they get their vendor's package with 'dydus gpu update'.");
        }

        int failed = check.Results.Count(r => r.Error is not null);
        int notChecked = check.Results.Count(r => r.CatalogPending);
        if (failed > 0)
        {
            Console.Error.WriteLine($"Note: the check failed for {failed} device(s); 'dydus check' lists them.");
        }

        if (notChecked > 0)
        {
            Console.Error.WriteLine($"Note: {notChecked} device(s) were not checked this time (the catalog was busy); run again later.");
        }

        return check.Failures.Count > 0 || failed > 0 || notChecked > 0;
    }

    internal static int Finish(IReadOnlyList<HistoryEntry> entries, bool json, int exitCode, bool restart = false)
    {
        restart |= entries.Any(e => e.Result == InstallResult.RebootRequired);
        exitCode = ExitCodes.With(exitCode, restart);
        if (json)
        {
            Console.WriteLine(new InstallHistory(InstallHistory.CurrentSchemaVersion, entries).Serialize());
            return exitCode;
        }

        Console.WriteLine();
        foreach (var e in entries)
        {
            Console.WriteLine($" {e.DeviceName}: {LogLines.Versions(e)}  {LogLines.Result(e)}");
            if (LogLines.Message(e) is { } message)
            {
                Console.WriteLine($"     {message}");
            }
        }

        if (restart)
        {
            Console.WriteLine();
            Console.WriteLine("Restart Windows to finish the update. DYDUŚ never restarts on its own.");
        }

        Console.WriteLine();
        Console.WriteLine("Undo an update with 'dydus rollback <id>'; 'dydus history' lists the IDs.");
        return exitCode;
    }

    private static void PrintPlan(IReadOnlyList<DeviceUpdateCheck> plan, IReadOnlyList<CardPlan> cards, IReadOnlyList<GpuCheck> allCards, int manualOnly, bool all)
    {
        Console.WriteLine("Will install, in this order:");
        foreach (var c in plan)
        {
            Console.WriteLine($" {LogLines.Planned(c)}");
            Console.WriteLine($"     device {c.Device.InstanceId}");
        }

        foreach (var card in cards)
        {
            Console.WriteLine($" {LogLines.Planned(card)}");
            Console.WriteLine($"     device {card.Check.Gpu.Device.InstanceId}");

            // WHY said: no driver changes without the user knowing it.
            if (GpuChecker.AlsoUpdated(card.Check, allCards, [.. cards.Select(c => c.Check)]) is { Count: > 0 } others)
            {
                Console.WriteLine($"     the driver also goes onto: {string.Join(", ", others.Select(g => g.Device.DisplayName))}");
            }
        }

        if (all && manualOnly > 0)
        {
            Console.WriteLine($"{manualOnly} storage controller update(s) left out: name them with --device to install.");
        }

        Console.WriteLine();
    }

    private static void PrintIgnored(int ignored)
    {
        if (ignored > 0)
        {
            Console.WriteLine($"{ignored} ignored update(s) left out (see Settings in the app): name them with --device to install.");
        }
    }

    internal static bool Confirm(string question)
    {
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("No terminal to ask in; run again with --yes to go on without asking.");
            return false;
        }

        Console.Write($"{question} [y/N] ");
        return Console.ReadLine()?.Trim() is "y" or "Y" or "yes";
    }
}
