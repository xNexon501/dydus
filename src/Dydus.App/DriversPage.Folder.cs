using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// Drivers from a folder opened on the Tools tab (an offline folder or a driver backup): this PC's devices are compared
/// with the folder's packages, and the results screen, confirmation, restore point and install are the usual ones.
/// </summary>
public sealed partial class DriversPage
{
    /// <summary>The folder the shown results come from; null for a normal check.</summary>
    private FolderDrivers? _folder;

    private delegate Task<UpdateOutcome> FolderInstall(
        IReadOnlyList<DeviceUpdateCheck> plan,
        IReadOnlyList<CardPlan> cards,
        TargetPlatform platform,
        HistoryFile history,
        UpdateOptions options,
        IProgress<UpdateEvent> progress,
        Action<string> log,
        CancellationToken ct);

    /// <param name="Packages">Packages in the folder.</param>
    /// <param name="Message">Where the results come from, shown above them.</param>
    /// <param name="Cards">
    /// The graphics cards compared with the folder's drivers for them. Null for a folder that never has any (a driver backup): the
    /// results then point to the Graphics card tab.
    /// </param>
    private sealed record FolderDrivers(CheckRun Run, int Packages, string Message, IReadOnlyList<GpuCheck>? Cards, FolderInstall Install);

    /// <summary>Whether a folder can be opened now: no check or update runs on this tab.</summary>
    internal bool CanOpenFolder => !_updating && !IsChecking;

    /// <summary>
    /// Scans this PC and shows the drivers of <paramref name="folder"/> (an offline folder) for its devices. Nothing is
    /// downloaded; the network is not used.
    /// </summary>
    internal void OpenOfflineFolder(string folder) => OpenFolder($"the offline folder {folder}", (dump, platform, history, log) =>
    {
        var offline = OfflineDrivers.Check(folder, dump.Devices, platform, history);
        log($"{offline.Manifest.Count} packages in the folder, downloaded {offline.Manifest.CreatedUtc:yyyy-MM-dd HH:mm} UTC with DYDUŚ {offline.Manifest.ToolVersion}");
        foreach (var card in offline.Cards.Where(c => c.Offer is not null))
        {
            log($"Graphics card: {(card.HasUpdate ? LogLines.Planned(card) : $"{card.Gpu.Device.DisplayName}, {card.Offer!.Name} is in the folder: {card.State}")}");
        }

        return new FolderDrivers(
            offline.Run,
            offline.Manifest.Count,
            Strings.Format("Results_FromOfflineFolder", offline.Folder, LocalTime(offline.Manifest.CreatedUtc)),
            offline.Cards,
            (plan, cards, p, file, options, progress, runLog, ct) => Updater.RunAsync(plan, cards, offline, p, file, options, progress, runLog, ct));
    });

    /// <summary>The same for a driver backup made before a Windows reinstall.</summary>
    /// <param name="hasOlder">The folder the user picked holds older backups too; this one is the newest.</param>
    internal void OpenBackup(string folder, bool hasOlder) => OpenFolder($"the driver backup {folder}", (dump, platform, _, log) =>
    {
        var backup = ReinstallBackup.Check(folder, dump.Devices, platform);
        var manifest = backup.Manifest;
        log($"{manifest.Packages.Count} drivers in the backup, saved {manifest.CreatedUtc:yyyy-MM-dd HH:mm} UTC with DYDUŚ {manifest.ToolVersion} on {manifest.PcModel ?? "an unnamed PC"}");
        foreach (var bad in backup.Unusable)
        {
            log($"Can't be used: {bad.Package.DeviceName} ({bad.Package.Folder}): {bad.Reason}");
        }

        foreach (var bad in backup.UnusableAddons)
        {
            log($"Can't be used: the add-on {bad.Addon.Inf} ({bad.Addon.Folder}): {bad.Reason}");
        }

        string message = Strings.Format("Results_FromBackup", backup.Folder, LocalTime(manifest.CreatedUtc), manifest.PcModel ?? Strings.Get("Backup_UnknownPc"));
        if (backup.Unusable.Count > 0)
        {
            message += " " + Strings.Format("Results_BackupUnusable", string.Join(", ", backup.Unusable.Select(u => u.Package.DeviceName)));
        }

        if (hasOlder)
        {
            message += " " + Strings.Get("Results_BackupOlder");
        }

        return new FolderDrivers(
            backup.Run,
            manifest.Packages.Count,
            message,
            Cards: null,
            (plan, _, p, history, options, progress, runLog, ct) => Updater.RunAsync(plan, backup, p, history, options, progress, runLog, ct));
    });

    /// <param name="what">The folder, for the log.</param>
    /// <param name="read">Reads the folder and compares it with the scanned devices; runs on a worker thread.</param>
    private async void OpenFolder(string what, Func<HardwareDump, TargetPlatform, InstallHistory?, Action<string>, FolderDrivers> read)
    {
        if (!CanOpenFolder || !await TakeOverAsync())
        {
            return;
        }

        CloseOldMessages();
        var view = ShowSteps("Check_OfflineTitle", main: null, CheckSteps.Step("Step_Scan", "device scan"), CheckSteps.Step("Step_OfflineRead", "reading the folder"));
        var (scanStep, readStep) = (view.Items[0], view.Items[1]);
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        try
        {
            view.Run(scanStep);
            view.Log($"Scanning the hardware, then reading {what}");
            var dump = await Task.Run(UpdateChecker.TakeDump, cancel.Token);
            CheckSteps.Done(scanStep, Strings.Format("Step_ScanDone", dump.Devices.Count));
            view.Log($"{dump.Devices.Count} devices found");
            if (TargetPlatform.FromSystemInfo(dump.System) is not { } platform)
            {
                ShowError(Strings.Format("Error_Architecture", dump.System.Architecture));
                view.Save(LogResult.Failed, $"unsupported processor architecture {dump.System.Architecture}");
                return;
            }

            view.Run(readStep);

            // WHY the lines are collected: the read runs on a worker thread, and the log must have them before its end.
            var lines = new List<string>();
            var history = await Task.Run(() => EngineCalls.Current.OpenHistory(out _)?.Current, cancel.Token);
            var folder = await Task.Run(() => read(dump, platform, history, lines.Add), cancel.Token);
            Activity.ReadRestartDue(history);
            CheckSteps.Done(readStep, Strings.Format("Step_OfflineReadDone", folder.Packages));
            lines.ForEach(view.Log);
            view.Finish();
            LogOutcome(view, folder.Run);

            // WHY only now: until then Cancel goes back to the earlier results.
            DiscardAcerPack();
            _folder = folder;
            ShowResults(new CheckResults(dump, platform, folder.Run, view, ResultSource.Folder, DateTimeOffset.Now) { History = history });
        }
        catch (OperationCanceledException)
        {
            view.Log("Reading the folder cancelled");
            view.Save(LogResult.Cancelled, "cancelled");
            ShowLastResults();
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void method; a damaged folder or a stick pulled out must not end the app.
            view.Log($"Reading the folder failed: {ex.Message}");
            view.Save(LogResult.Failed, ex.Message);
            ShowError(Strings.Format("Error_OfflineFolder", ex.Message));
        }
        finally
        {
            _cancel = null;
            _stepTimer.Stop();
        }
    }

    private static string LocalTime(DateTimeOffset utc) => utc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
}
