using System.Globalization;
using Dydus.Core.DriverPackages;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Core.Offline;
using Dydus.Core.Settings;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// The Tools tab, "PC without internet": (1) save this PC's device list to a folder (a USB stick),
/// (2) on a PC with internet, check that list and download its drivers into the folder, (3) back on the first PC,
/// open the folder on the Drivers tab and install from it as usual.
/// </summary>
public sealed partial class ToolsPage
{
    private SavedList? _offline;
    private List<OfflineRow> _offlineRows = [];

    /// <summary>A saved list checked on this PC (step 2): its folder, the list and the check.</summary>
    private sealed record SavedList(string Folder, HardwareDump List, TargetPlatform Platform, CheckRun Run, IReadOnlyList<GpuCheck> Cards);

    /// <summary>The user opened an offline folder to install from (step 3); the Drivers tab takes it.</summary>
    internal event EventHandler<string>? OpenOfflineFolderRequested;

    private void OnOfflineStepChecked(object sender, RoutedEventArgs e) => UpdateOfflineTotal();

    private async void OnSaveListClick(object sender, RoutedEventArgs e)
    {
        if (FolderBusy || await PickOfflineFolderAsync("Offline_PickSave") is not { } folder)
        {
            return;
        }

        try
        {
            if (OfflineDrivers.HasList(folder) && !await ConfirmReplaceListAsync(folder))
            {
                return;
            }

            await RunStepAsync(OfflineStatus, Strings.Get("Offline_Saving"), stoppable: false, async _ =>
            {
                string readme = Strings.Get("Offline_Readme").ReplaceLineEndings("\r\n");
                var list = await Task.Run(() => OfflineDrivers.SaveList(folder, readme));
                ClearOfflineList();
                MarkDone(OfflineStep1);
                ShowOfflineResult(InfoBarSeverity.Success, Strings.Get("Offline_SavedTitle"), Strings.Format("Offline_Saved", list.Devices.Count, folder));
            });
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void handler; a stick pulled out or a read-only folder must not end the app.
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Offline_SaveFailed", ex.Message));
        }
    }

    private async Task<bool> ConfirmReplaceListAsync(string folder)
    {
        int downloaded = 0;
        try
        {
            downloaded = OfflineDrivers.ReadManifest(folder)?.Count ?? 0;
        }
        catch (InvalidDataException)
        {
            // A damaged manifest is replaced as well; the question is the same.
        }

        var dialog = Dialogs.Create(
            XamlRoot,
            Strings.Get("Offline_ReplaceTitle"),
            Dialogs.Text(downloaded > 0 ? Strings.Format("Offline_ReplaceBodyDrivers", folder, downloaded) : Strings.Format("Offline_ReplaceBody", folder)),
            primary: Strings.Get("Offline_ReplaceButton"),
            secondary: null,
            close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Close;
        return !Dialogs.AnyOpen && await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private async void OnDownloadForClick(object sender, RoutedEventArgs e)
    {
        if (FolderBusy || await PickOfflineFolderAsync("Offline_PickDownload") is not { } folder)
        {
            return;
        }

        HardwareDump list;
        try
        {
            if (!OfflineDrivers.HasList(folder))
            {
                ShowOfflineResult(InfoBarSeverity.Warning, Strings.Get("Offline_NoListTitle"), Strings.Format("Offline_NoList", folder));
                return;
            }

            list = OfflineDrivers.ReadList(folder);
        }
        catch (Exception ex)
        {
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Offline_ListUnreadable", ex.Message));
            return;
        }

        if (TargetPlatform.FromSystemInfo(list.System) is not { } platform)
        {
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Error_Architecture", list.System.Architecture));
            return;
        }

        ClearOfflineList();
        var runLog = new RunLog(LogKind.Check, DateTimeOffset.UtcNow);
        runLog.Line($"Checking the saved device list in {folder}: {list.System.SystemManufacturer} {list.System.SystemProductName}, {list.Devices.Count} devices, saved {list.CreatedUtc:yyyy-MM-dd HH:mm} UTC with DYDUŚ {list.ToolVersion}");
        try
        {
            await RunStepAsync(OfflineStatus, Strings.Format("Offline_Checking", PcName(list)), stoppable: true, async ct =>
            {
                var progress = new Progress<CheckEvent>(OnOfflineCheckEvent);

                // WHY side by side: they ask different sites, and neither needs the other's answer.
                var checkingCards = Task.Run(() => CheckListCardsAsync(list, runLog, ct), CancellationToken.None);
                CheckRun run;
                try
                {
                    run = await Task.Run(() => UpdateChecker.CheckAsync(list, platform, fromDump: true, history: null, progress, LogTo(runLog), ct), ct);
                }
                finally
                {
                    await ((Task)checkingCards).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                }

                var cards = await checkingCards;
                foreach (var card in cards)
                {
                    runLog.Line(card.HasUpdate ? $"Update: {LogLines.Planned(card)}"
                        : $"{card.Gpu.Device.DisplayName}: {card.Error ?? (card.NotChecked ? "not checked, the list was saved with an older DYDUŚ" : card.State?.ToString() ?? "no driver found")}");
                }

                SaveCheckLog(runLog, run);
                _offline = new SavedList(folder, list, platform, run, cards);
                ShowOfflineRows(keepSelection: false);
            });
        }
        catch (OperationCanceledException)
        {
            AppLogs.Save(runLog, LogResult.Cancelled, "cancelled");
        }
        catch (Exception ex)
        {
            AppLogs.SaveFailure(runLog, ex.Message);
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Offline_CheckFailed", ex.Message));
        }
    }

    /// <summary>The list's graphics cards, each with its maker's newest driver on the usual channel. A failure only costs the cards.</summary>
    private async Task<IReadOnlyList<GpuCheck>> CheckListCardsAsync(HardwareDump list, RunLog log, CancellationToken ct)
    {
        try
        {
            return await GpuChecker.CheckListAsync(list, new GpuChannels(), LogTo(log), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return [.. GpuDevices.Find(list.Devices).Select(g => new GpuCheck(g, null, null, null, null, ex.Message))];
        }
    }

    /// <summary>"Check the rest": the devices left out because the catalog was busy.</summary>
    private async void OnOfflineContinueClick(object sender, RoutedEventArgs e)
    {
        if (FolderBusy || _offline is not { } offline)
        {
            return;
        }

        var runLog = new RunLog(LogKind.Check, DateTimeOffset.UtcNow);
        runLog.Line($"Checking the rest of the saved device list in {offline.Folder} in the Microsoft Update Catalog");
        try
        {
            await RunStepAsync(OfflineStatus, Strings.Format("Offline_Checking", PcName(offline.List)), stoppable: true, async ct =>
            {
                var progress = new Progress<CheckEvent>(OnOfflineCheckEvent);
                var run = await Task.Run(() => UpdateChecker.ContinueAsync(offline.Run, offline.Platform, history: null, progress, LogTo(runLog), ct), ct);
                SaveCheckLog(runLog, run);
                _offline = offline with { Run = run };
                ShowOfflineRows(keepSelection: true);
            });
        }
        catch (OperationCanceledException)
        {
            AppLogs.Save(runLog, LogResult.Cancelled, "cancelled");
        }
        catch (Exception ex)
        {
            AppLogs.SaveFailure(runLog, ex.Message);
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Offline_CheckFailed", ex.Message));
        }
    }

    private async void OnOfflineDownloadClick(object sender, RoutedEventArgs e)
    {
        var chosen = _offlineRows.Where(r => r.Selected == true && r.CanSelect).ToList();
        if (FolderBusy || _offline is not { } offline || chosen.Count == 0)
        {
            return;
        }

        // WHY the default settings: this PC's ignore list names this PC's devices, not the other PC's. Named devices,
        // so a ticked storage controller is included.
        var plan = UpdatePlanner.Plan(offline.Run, offline.List.Devices, [.. chosen.Where(r => r.Card is null).Select(r => r.Device.InstanceId)], AppSettings.Default);
        var cardRows = chosen.Where(r => r.Card is not null).ToList();
        List<GpuCheck> cards = [.. cardRows.Select(r => r.Card!)];

        // The cards come last, as in the download.
        List<OfflineRow> rows = [.. plan.Items.Select(i => chosen.First(r => r.Device.InstanceId == i.Device.InstanceId)), .. cardRows];
        foreach (var skipped in plan.Skipped)
        {
            chosen.First(r => r.Device.InstanceId == skipped.Check.Device.InstanceId).SetStatus(Strings.Format("Offline_RowSkipped", skipped.Reason), problem: true);
        }

        if (rows.Count == 0)
        {
            return;
        }

        OfflineStatus.CloseResult();
        var runLog = new RunLog(LogKind.OfflineDownload, DateTimeOffset.UtcNow);
        OfflineStatus.ShowLog(runLog);
        runLog.Line($"Downloading into {offline.Folder} for the device list of {PcName(offline.List)}, saved {offline.List.CreatedUtc:yyyy-MM-dd HH:mm} UTC");
        foreach (var item in plan.Items)
        {
            runLog.Line($"Planned: {LogLines.Planned(item)}");
        }

        foreach (var card in cards)
        {
            runLog.Line($"Planned: {LogLines.Planned(card)}");
        }

        foreach (var row in rows)
        {
            row.SetStatus(Strings.Get("Item_Queued"));
        }

        var finished = new HashSet<int>();
        try
        {
            await RunStepAsync(OfflineStatus, Strings.Get("Offline_Downloading"), stoppable: true, async ct =>
            {
                var progress = new Progress<UpdateEvent>(ev =>
                {
                    if (LogLines.Event(ev) is { } line)
                    {
                        runLog.Line(line);
                    }

                    OnOfflineDownloadEvent(rows, finished, ev);
                });
                var outcome = await Task.Run(
                    () => OfflineDrivers.DownloadAsync(offline.Folder, offline.List, plan.Items, cards, offline.Platform, new UpdateOptions().MaxParallelDownloads, progress, runLog.Line, ct),
                    CancellationToken.None);
                ShowDownloadOutcome(runLog, rows, outcome, offline.Folder);
            });
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void handler (a folder with another list's drivers, the work folder refused).
            AppLogs.SaveFailure(runLog, ex.Message);

            // The rest did not get its turn: "Waiting" would stay there for good.
            foreach (int i in Enumerable.Range(0, rows.Count).Where(i => !finished.Contains(i)))
            {
                rows[i].ClearStatus();
            }

            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Offline_DownloadFailed", ex.Message));
        }

        UpdateOfflineTotal();
    }

    private static void OnOfflineDownloadEvent(List<OfflineRow> rows, HashSet<int> finished, UpdateEvent e)
    {
        switch (e)
        {
            case DownloadStarted d:
                rows[d.Index].SetStatus(Strings.Get("Item_Downloading"));
                break;
            case DownloadProgressed { Progress: { TotalBytes: > 0 and { } total } p } d:
                rows[d.Index].SetStatus(Strings.Format("Offline_RowDownloading", (int)(p.Bytes * 100 / total)));
                break;
            case CatalogBusyWait q when q.Index >= 0 && q.Index < rows.Count:
                rows[q.Index].SetStatus(RunText.CatalogWait(q.Wait));
                break;
            case VerifyStarted v:
                rows[v.Index].SetStatus(Strings.Get("Item_Verifying"));
                break;
            case SaveStarted s:
                rows[s.Index].SetStatus(Strings.Get("Offline_RowSaving"));
                break;
            case SaveProgressed s:
                rows[s.Index].SetStatus(Strings.Format(s.ReadingBack ? "Offline_RowReadingBack" : "Offline_RowSavingPercent", s.Percent));
                break;
            case DownloadFinished f:
                rows[f.Index].SetStatus(Strings.Get("Offline_RowDownloaded"));
                break;
            case PackageSaved s:
                finished.Add(s.Index);
                rows[s.Index].SetStatus(Strings.Get("Offline_RowSaved"));
                break;
            case PackageNotSaved n:
                finished.Add(n.Index);
                rows[n.Index].SetStatus(
                    n.Entry.Result switch
                    {
                        OfflineSaveResult.AlreadyInFolder => Strings.Get("Offline_RowAlreadyInFolder"),
                        OfflineSaveResult.NotAnUpdate => Strings.Format("Offline_RowNotAnUpdate", n.Entry.Message ?? ""),
                        OfflineSaveResult.BadDrive => Strings.Get("Offline_RowBadDrive"),
                        OfflineSaveResult.Cancelled => Strings.Get("Offline_RowCancelled"),
                        _ => Strings.Format("Offline_RowFailed", n.Entry.Message ?? ""),
                    },
                    problem: n.Entry.Result is OfflineSaveResult.Failed or OfflineSaveResult.NotAnUpdate or OfflineSaveResult.BadDrive);
                break;
        }
    }

    private void ShowDownloadOutcome(RunLog runLog, List<OfflineRow> rows, OfflineDownloadOutcome outcome, string folder)
    {
        int inFolder = 0;
        for (int i = 0; i < outcome.Entries.Count; i++)
        {
            runLog.Line($"{outcome.Entries[i].Device.DisplayName}: {(outcome.Entries[i].Result == OfflineSaveResult.Saved ? "saved" : LogLines.NotSaved(outcome.Entries[i]))}");
            if (outcome.Entries[i].Result is OfflineSaveResult.Saved or OfflineSaveResult.AlreadyInFolder)
            {
                inFolder++;
                rows[i].Selected = false;
                rows[i].CanSelect = false;
            }
        }

        bool all = inFolder == outcome.Entries.Count;
        string summary = $"{inFolder} of {outcome.Entries.Count} packages are in the folder";
        AppLogs.Save(runLog, outcome.Cancelled ? LogResult.Cancelled : all ? LogResult.Succeeded : LogResult.Failed, summary);
        RefreshOfflineList();
        if (inFolder > 0 && !outcome.Cancelled)
        {
            MarkDone(OfflineStep2);
        }

        // WHY before everything else: it is the one thing here that the user has to do something about.
        if (outcome.Entries.Any(e => e.Result == OfflineSaveResult.BadDrive))
        {
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Drive_BadTitle"), Strings.Get("Drive_Bad"));
        }
        else if (outcome.Cancelled)
        {
            ShowOfflineResult(InfoBarSeverity.Informational, Strings.Get("Offline_DownloadStoppedTitle"), Strings.Format("Offline_DownloadStopped", inFolder, outcome.Entries.Count, folder));
        }
        else if (inFolder == 0)
        {
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Offline_NothingSavedTitle"), Strings.Get("Offline_NothingSaved"));
        }
        else
        {
            ShowOfflineResult(
                all ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                Strings.Get(all ? "Offline_DownloadedTitle" : "Offline_PartlyDownloadedTitle"),
                Strings.Format("Offline_Downloaded", inFolder, outcome.Entries.Count, folder));
        }
    }

    private async void OnInstallFromClick(object sender, RoutedEventArgs e)
    {
        if (FolderBusy || await PickOfflineFolderAsync("Offline_PickInstall") is not { } folder)
        {
            return;
        }

        try
        {
            if (OfflineDrivers.ReadManifest(folder) is not { Count: > 0 })
            {
                ShowOfflineResult(InfoBarSeverity.Warning, Strings.Get("Offline_NoDriversTitle"), Strings.Format("Offline_NoDrivers", folder));
                return;
            }
        }
        catch (Exception ex)
        {
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Error_OfflineFolder", ex.Message));
            return;
        }

        if (DriversTabBusy(OfflineStatus))
        {
            return;
        }

        OfflineStatus.CloseResult();
        OpenOfflineFolderRequested?.Invoke(this, folder);
    }

    private void OnOfflineCheckEvent(CheckEvent e)
    {
        string? text = e switch
        {
            OemCatalogStarted o => Strings.Format("Offline_CheckingOem", o.Source),
            CatalogProgressed p => Strings.Format("Offline_CheckingCatalog", p.Done, p.Total),
            _ => null,
        };
        if (text is not null && FolderBusy && !OfflineStatus.IsStopping)
        {
            OfflineStatus.BusyText = text;
        }
    }

    /// <summary>The list's updates, network adapters first, with the notes about what the check could not cover.</summary>
    private void ShowOfflineRows(bool keepSelection)
    {
        if (_offline is not { } offline)
        {
            return;
        }

        var before = _offlineRows.ToDictionary(r => r.Device.InstanceId, StringComparer.OrdinalIgnoreCase);
        var run = offline.Run;
        var devices = offline.List.Devices
            .DistinctBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(d => d.InstanceId, StringComparer.OrdinalIgnoreCase);
        _offlineRows = [.. run.Results
            .Where(r => r.Status == DeviceStatus.UpdateAvailable && r.Check?.Best is not null)
            .Select(r => new OfflineRow(r.Check!, SoftwareComponents.IsComponent(r.Device) ? SoftwareComponents.Owner(r.Device, devices.GetValueOrDefault) : null))
            .Concat(offline.Cards.Where(c => c.HasUpdate && GpuChecker.CanTickInScan(c, run.Gpus)).Select(c => new OfflineRow(c)))
            .OrderBy(r => !r.IsNetwork)
            .ThenBy(r => r.Card is null)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)];
        if (keepSelection)
        {
            foreach (var row in _offlineRows)
            {
                if (before.TryGetValue(row.Device.InstanceId, out var old))
                {
                    row.Selected = old.Selected;
                    row.CanSelect = old.CanSelect;
                }
            }
        }

        if (FolderManifest(offline) is { } manifest)
        {
            foreach (var row in _offlineRows.Where(r => r.IsIn(manifest)))
            {
                row.MarkInFolder();
            }
        }

        int notChecked = run.Results.Count(r => r.CatalogPending);
        OfflineRestBar.Message = Strings.Format("Offline_NotChecked", notChecked);
        OfflineRestBar.IsOpen = notChecked > 0;
        OfflineListTitle.Text = Strings.Format("Offline_ListTitle", PcName(offline.List), offline.List.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        MarkDone(OfflineStep1);

        // WHY a warning only for adapters that don't work: a card with a working driver already has internet; one
        // without a driver, or with a problem, is the reason for this whole step.
        var noDriver = run.Results
            .Where(r => NetworkAdapters.IsNetworkAdapter(r.Device) && r.Status != DeviceStatus.UpdateAvailable && !r.CatalogPending
                && (r.Device.Driver is null || r.Device.ProblemCode is > 0))
            .Select(r => r.Device.DisplayName)
            .ToList();
        OfflineNetworkBar.Message = Strings.Format("Offline_NoNetworkDriver", string.Join(", ", noDriver));
        OfflineNetworkBar.IsOpen = noDriver.Count > 0;

        // WHY said: without the row nobody would know that the card's driver is missing in the folder.
        List<string> cardNotes =
        [
            .. GpuChecker.NeedsNewList(offline.List) ? [Strings.Get("Offline_CardOldList")] : Array.Empty<string>(),
            .. offline.Cards.Where(c => c.Error is not null).Select(GpuRow.StateText).Distinct(),
            .. offline.Cards.Any(c => c.Error is not null) ? [Strings.Get("Offline_CardFailed")] : Array.Empty<string>(),

            // WHY already here: they could not go in from the folder, and each has about 1 GB.
            .. offline.Cards.Any(c => c.HasUpdate && !GpuChecker.CanTickInScan(c, run.Gpus)) ? [Strings.Get("Card_NotTogether")] : Array.Empty<string>(),
        ];
        OfflineCardBar.Message = string.Join(" ", cardNotes);
        OfflineCardBar.IsOpen = cardNotes.Count > 0;

        if (_offlineRows.Count == 0)
        {
            ShowOfflineResult(InfoBarSeverity.Informational, Strings.Get("Offline_NoneFoundTitle"), Strings.Get("Offline_NoneFound"));
        }

        RefreshOfflineList();
    }

    /// <summary>
    /// The folder's manifest when it belongs to the checked list; null when nothing was downloaded yet, or when it
    /// can't be used (the download then says why).
    /// </summary>
    private static OfflineManifest? FolderManifest(SavedList offline)
    {
        try
        {
            return OfflineDrivers.ReadManifest(offline.Folder) is { } manifest && manifest.ListCreatedUtc == offline.List.CreatedUtc ? manifest : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void RefreshOfflineList()
    {
        OfflineList.ItemsSource = null;
        OfflineList.ItemsSource = _offlineRows;
        UpdateOfflineTotal();
    }

    private void ClearOfflineList()
    {
        _offline = null;
        _offlineRows = [];
        OfflineList.ItemsSource = null;
        OfflineRestBar.IsOpen = false;
        OfflineNetworkBar.IsOpen = false;
        OfflineCardBar.IsOpen = false;
        OfflineStatus.CloseResult();
        OfflineStatus.HideLog();
        UpdateOfflineTotal();
    }

    /// <summary>Shows the chosen step: its text or its list, and the bar's button for it.</summary>
    private void UpdateOfflineTotal()
    {
        bool saving = OfflineStep1.IsChecked == true;
        bool downloading = OfflineStep2.IsChecked == true;
        bool installing = OfflineStep3.IsChecked == true;
        bool list = downloading && _offline is not null;
        bool any = downloading && _offlineRows.Count > 0;
        OfflineStep1Text.Visibility = Show(saving);
        OfflineStep2Text.Visibility = Show(downloading && !list);
        OfflineStep3Text.Visibility = Show(installing);
        OfflineFound.Visibility = Show(list);
        SaveListButton.Visibility = Show(saving);
        DownloadForButton.Visibility = Show(downloading);
        DownloadForButton.Content = Strings.Get(list ? "Offline_OtherFolder" : "Offline_DownloadFor/Content");
        SetMain(DownloadForButton, !any);
        OfflineDownloadButton.Visibility = Show(any);
        InstallFromButton.Visibility = Show(installing);
        OfflineFolderText.Text = list ? Strings.Format("Offline_Folder", _offline!.Folder) : "";

        var chosen = _offlineRows.Where(r => r.Selected == true && r.CanSelect).ToList();

        // WHY 0 for a card that shares its installer with one before it: it is downloaded once.
        List<long?> sizes = [.. chosen.Select((r, i) => r.Card?.Offer!.DownloadUrl is { } url && chosen.Take(i).Any(o => o.Card?.Offer!.DownloadUrl == url) ? 0 : r.Bytes)];
        long known = sizes.Sum(s => s ?? 0);
        bool someUnknown = sizes.Contains(null);
        string size = StoreCleanup.FormatSize(known, CultureInfo.CurrentCulture);
        OfflineTotalText.Text = !any ? "" : Strings.Format(someUnknown ? "Offline_TotalAtLeast" : "Offline_Total", chosen.Count, size);
        OfflineDownloadButton.IsEnabled = !FolderBusy && chosen.Count > 0;
    }

    /// <summary>Puts a check mark in place of the step's number.</summary>
    private static void MarkDone(RadioButton step) => step.Tag = "\u2713";

    private void ShowOfflineResult(InfoBarSeverity severity, string title, string message) =>
        OfflineStatus.ShowResult(severity, title, message);

    /// <summary>The offline folder for the folder the user picks, or null when the dialog was cancelled.</summary>
    private async Task<string?> PickOfflineFolderAsync(string titleKey) =>
        await PickFolderAsync(OfflineStatus, titleKey) is { } picked ? OfflineDrivers.Resolve(picked) : null;

    /// <summary>The engine's log callback, queued on the UI thread so its lines keep their order.</summary>
    private Action<string> LogTo(RunLog log) => line => DispatcherQueue.TryEnqueue(() => log.Line(line));

    private static void SaveCheckLog(RunLog log, CheckRun run)
    {
        foreach (string note in run.Notes)
        {
            log.Line($"Note: {note}");
        }

        foreach (var result in run.Results.Where(r => r.Status == DeviceStatus.UpdateAvailable && r.Check?.Best is not null))
        {
            log.Line($"Update: {LogLines.Planned(result.Check!)}");
        }

        int updates = run.Results.Count(r => r.Status == DeviceStatus.UpdateAvailable);
        int notChecked = run.Results.Count(r => r.CatalogPending);
        string summary = $"{run.Results.Count} devices of the saved list, {updates} with an update"
            + (notChecked > 0 ? $", {notChecked} not checked in the Microsoft Update Catalog yet" : "");
        log.Line($"Done: {summary}");
        AppLogs.Save(log, LogResult.Succeeded, summary);
    }

    private static string PcName(HardwareDump list) =>
        string.Join(" ", new[] { list.System.SystemManufacturer, list.System.SystemProductName }.Where(s => !string.IsNullOrWhiteSpace(s))) is { Length: > 0 } name
            ? name
            : Strings.Get("Offline_UnknownPc");
}
