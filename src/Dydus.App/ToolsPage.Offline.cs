using System.Globalization;
using Dydus.Core.DriverPackages;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Core.Offline;
using Dydus.Core.Settings;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Dydus.App;

/// <summary>
/// The "PC without internet" section of the Tools tab: (1) save this PC's device list to a folder (a USB stick),
/// (2) on a PC with internet, check that list and download its drivers into the folder, (3) back on the first PC,
/// open the folder on the Drivers tab and install from it as usual.
/// </summary>
public sealed partial class ToolsPage
{
    private SavedList? _offline;
    private List<OfflineRow> _offlineRows = [];
    private CancellationTokenSource? _offlineCancel;
    private TaskCompletionSource? _offlineDone;

    /// <summary>A saved list checked on this PC (step 2): its folder, the list and the check.</summary>
    private sealed record SavedList(string Folder, HardwareDump List, TargetPlatform Platform, CheckRun Run);

    /// <summary>The user opened an offline folder to install from (step 3); the Drivers tab takes it.</summary>
    internal event EventHandler<string>? OpenOfflineFolderRequested;

    /// <summary>Whether the Drivers tab can open a folder now; set by the window.</summary>
    internal Func<bool> CanOpenOfflineFolder { get; set; } = () => true;

    private bool OfflineBusy => _offlineDone is not null;

    private async void OnSaveListClick(object sender, RoutedEventArgs e)
    {
        if (OfflineBusy || await PickOfflineFolderAsync("Offline_PickSave") is not { } folder)
        {
            return;
        }

        try
        {
            if (OfflineDrivers.HasList(folder) && !await ConfirmReplaceListAsync(folder))
            {
                return;
            }

            await RunOfflineAsync(Strings.Get("Offline_Saving"), stoppable: false, async _ =>
            {
                string readme = Strings.Get("Offline_Readme").ReplaceLineEndings("\r\n");
                var list = await Task.Run(() => OfflineDrivers.SaveList(folder, readme));
                ClearOfflineList();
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
            downloaded = OfflineDrivers.ReadManifest(folder)?.Packages.Count ?? 0;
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
        if (OfflineBusy || await PickOfflineFolderAsync("Offline_PickDownload") is not { } folder)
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
            await RunOfflineAsync(Strings.Format("Offline_Checking", PcName(list)), stoppable: true, async ct =>
            {
                var progress = new Progress<CheckEvent>(OnOfflineCheckEvent);
                var run = await Task.Run(() => UpdateChecker.CheckAsync(list, platform, fromDump: true, graphicsCheckFollows: false, history: null, progress, LogTo(runLog), ct), ct);
                SaveCheckLog(runLog, run);
                _offline = new SavedList(folder, list, platform, run);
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

    /// <summary>"Check the rest": the devices the catalog's request limit left out, once it allows requests again.</summary>
    private async void OnOfflineContinueClick(object sender, RoutedEventArgs e)
    {
        if (OfflineBusy || _offline is not { } offline)
        {
            return;
        }

        var runLog = new RunLog(LogKind.Check, DateTimeOffset.UtcNow);
        runLog.Line($"Checking the rest of the saved device list in {offline.Folder} in the Microsoft Update Catalog");
        try
        {
            await RunOfflineAsync(Strings.Format("Offline_Checking", PcName(offline.List)), stoppable: true, async ct =>
            {
                var progress = new Progress<CheckEvent>(OnOfflineCheckEvent);
                var run = await Task.Run(() => UpdateChecker.ContinueAsync(offline.Run, offline.Platform, progress, LogTo(runLog), ct), ct);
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
        if (OfflineBusy || _offline is not { } offline || chosen.Count == 0)
        {
            return;
        }

        // WHY the default settings: this PC's ignore list names this PC's devices, not the other PC's. Named devices,
        // so a ticked storage controller is included.
        var plan = UpdatePlanner.Plan(offline.Run, offline.List.Devices, [.. chosen.Select(r => r.Check.Device.InstanceId)], AppSettings.Default);
        var rows = plan.Items.Select(i => chosen.First(r => r.Check.Device.InstanceId == i.Device.InstanceId)).ToList();
        foreach (var skipped in plan.Skipped)
        {
            chosen.First(r => r.Check.Device.InstanceId == skipped.Check.Device.InstanceId).SetStatus(Strings.Format("Offline_RowSkipped", skipped.Reason), problem: true);
        }

        if (plan.Items.Count == 0)
        {
            return;
        }

        OfflineResultBar.IsOpen = false;
        var runLog = new RunLog(LogKind.OfflineDownload, DateTimeOffset.UtcNow);
        OfflineLogView.Attach(runLog);
        OfflineLogView.Visibility = Visibility.Visible;
        runLog.Line($"Downloading into {offline.Folder} for the device list of {PcName(offline.List)}, saved {offline.List.CreatedUtc:yyyy-MM-dd HH:mm} UTC");
        foreach (var item in plan.Items)
        {
            runLog.Line($"Planned: {LogLines.Planned(item)}");
        }

        foreach (var row in rows)
        {
            row.SetStatus(Strings.Get("Item_Queued"));
        }

        try
        {
            await RunOfflineAsync(Strings.Get("Offline_Downloading"), stoppable: true, async ct =>
            {
                var progress = new Progress<UpdateEvent>(ev =>
                {
                    if (LogLines.Event(ev) is { } line)
                    {
                        runLog.Line(line);
                    }

                    OnOfflineDownloadEvent(rows, ev);
                });
                var outcome = await Task.Run(
                    () => OfflineDrivers.DownloadAsync(offline.Folder, offline.List, plan.Items, offline.Platform, new UpdateOptions().MaxParallelDownloads, progress, runLog.Line, ct),
                    CancellationToken.None);
                ShowDownloadOutcome(runLog, rows, outcome, offline.Folder);
            });
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void handler (a folder with another list's drivers, the work folder refused).
            AppLogs.SaveFailure(runLog, ex.Message);
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Offline_DownloadFailed", ex.Message));
        }

        UpdateOfflineTotal();
    }

    private static void OnOfflineDownloadEvent(List<OfflineRow> rows, UpdateEvent e)
    {
        switch (e)
        {
            case DownloadStarted d:
                rows[d.Index].SetStatus(Strings.Get("Item_Downloading"));
                break;
            case DownloadProgressed { Progress: { TotalBytes: > 0 and { } total } p } d:
                rows[d.Index].SetStatus(Strings.Format("Offline_RowDownloading", (int)(p.Bytes * 100 / total)));
                break;
            case CatalogQuotaWait q when q.Index >= 0 && q.Index < rows.Count:
                rows[q.Index].SetStatus(RunText.CatalogWait(q.Wait));
                break;
            case VerifyStarted v:
                rows[v.Index].SetStatus(Strings.Get("Item_Verifying"));
                break;
            case PackageSaved s:
                rows[s.Index].SetStatus(Strings.Get("Offline_RowSaved"));
                break;
            case PackageNotSaved n:
                rows[n.Index].SetStatus(
                    n.Entry.Result switch
                    {
                        OfflineSaveResult.AlreadyInFolder => Strings.Get("Offline_RowAlreadyInFolder"),
                        OfflineSaveResult.NotAnUpdate => Strings.Format("Offline_RowNotAnUpdate", n.Entry.Message ?? ""),
                        OfflineSaveResult.Cancelled => Strings.Get("Offline_RowCancelled"),
                        _ => Strings.Format("Offline_RowFailed", n.Entry.Message ?? ""),
                    },
                    problem: n.Entry.Result is OfflineSaveResult.Failed or OfflineSaveResult.NotAnUpdate);
                break;
        }
    }

    private void ShowDownloadOutcome(RunLog runLog, List<OfflineRow> rows, OfflineDownloadOutcome outcome, string folder)
    {
        int inFolder = 0;
        for (int i = 0; i < outcome.Entries.Count; i++)
        {
            runLog.Line($"{outcome.Entries[i].Item.Device.DisplayName}: {(outcome.Entries[i].Result == OfflineSaveResult.Saved ? "saved" : LogLines.NotSaved(outcome.Entries[i]))}");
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
        if (outcome.Cancelled)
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
        if (OfflineBusy || await PickOfflineFolderAsync("Offline_PickInstall") is not { } folder)
        {
            return;
        }

        try
        {
            if (OfflineDrivers.ReadManifest(folder) is not { Packages.Count: > 0 })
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

        if (!CanOpenOfflineFolder())
        {
            ShowOfflineResult(InfoBarSeverity.Warning, Strings.Get("Offline_DriversBusyTitle"), Strings.Get("Offline_DriversBusy"));
            return;
        }

        OfflineResultBar.IsOpen = false;
        OpenOfflineFolderRequested?.Invoke(this, folder);
    }

    private void OnOfflineStopClick(object sender, RoutedEventArgs e) => StopOffline();

    /// <summary>
    /// Stops a running check or download of step 2; the task completes once it has ended (a package half written to
    /// the folder is removed). Null when none runs.
    /// </summary>
    internal Task? StopOffline()
    {
        if (_offlineDone is not { } done)
        {
            return null;
        }

        OfflineStopButton.IsEnabled = false;
        OfflineBusyText.Text = Strings.Get("Offline_Stopping");
        _offlineCancel?.Cancel();
        return done.Task;
    }

    private void OnOfflineRowClick(object sender, RoutedEventArgs e) => UpdateOfflineTotal();

    /// <summary>Runs one step with the busy line (and Stop when <paramref name="stoppable"/>); one step at a time.</summary>
    private async Task RunOfflineAsync(string busyText, bool stoppable, Func<CancellationToken, Task> work)
    {
        using var cancel = new CancellationTokenSource();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _offlineCancel = cancel;
        _offlineDone = done;
        SetOfflineBusy(true, busyText, stoppable);
        try
        {
            await work(cancel.Token);
        }
        finally
        {
            _offlineCancel = null;
            _offlineDone = null;
            SetOfflineBusy(false, "", stoppable: false);
            done.SetResult();
        }
    }

    private void SetOfflineBusy(bool busy, string text, bool stoppable)
    {
        OfflineBusyText.Text = text;
        OfflineBusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        OfflineStopButton.Visibility = busy && stoppable ? Visibility.Visible : Visibility.Collapsed;
        OfflineStopButton.IsEnabled = true;
        SaveListButton.IsEnabled = !busy;
        DownloadForButton.IsEnabled = !busy;
        InstallFromButton.IsEnabled = !busy;
        OfflineContinueButton.IsEnabled = !busy;
        OfflineList.IsEnabled = !busy;
        UpdateOfflineTotal();
    }

    private void OnOfflineCheckEvent(CheckEvent e)
    {
        string? text = e switch
        {
            OemCatalogStarted o => Strings.Format("Offline_CheckingOem", o.Source),
            CatalogDeviceStarted d => Strings.Format("Offline_CheckingCatalog", d.Number, d.Total),
            _ => null,
        };
        if (text is not null && OfflineBusy && OfflineStopButton.IsEnabled)
        {
            OfflineBusyText.Text = text;
        }
    }

    /// <summary>The list's updates, network adapters first, with the notes about what the check could not cover.</summary>
    private void ShowOfflineRows(bool keepSelection)
    {
        if (_offline is not { } offline)
        {
            return;
        }

        var before = _offlineRows.ToDictionary(r => r.Check.Device.InstanceId, StringComparer.OrdinalIgnoreCase);
        var run = offline.Run;
        _offlineRows = [.. run.Results
            .Where(r => r.Status == DeviceStatus.UpdateAvailable && r.Check?.Best is not null)
            .Select(r => new OfflineRow(r.Check!))
            .OrderBy(r => !r.IsNetwork)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)];
        if (keepSelection)
        {
            foreach (var row in _offlineRows)
            {
                if (before.TryGetValue(row.Check.Device.InstanceId, out var old))
                {
                    row.Selected = old.Selected;
                    row.CanSelect = old.CanSelect;
                }
            }
        }

        if (FolderManifest(offline) is { } manifest)
        {
            foreach (var row in _offlineRows.Where(r => OfflineDrivers.HasPackage(manifest, r.Check.Best!.Candidate)))
            {
                row.MarkInFolder();
            }
        }

        int notChecked = run.Results.Count(r => r.CatalogPending);
        string note = Strings.Get("Offline_ListNote");
        if (notChecked > 0)
        {
            note += " " + Strings.Format("Offline_NotChecked", notChecked);
        }

        OfflineNoteBar.Title = Strings.Format("Offline_ListTitle", PcName(offline.List), offline.List.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));
        OfflineNoteBar.Message = note;
        OfflineContinueButton.Visibility = notChecked > 0 ? Visibility.Visible : Visibility.Collapsed;
        OfflineNoteBar.IsOpen = true;

        // WHY a warning only for adapters that don't work: a card with a working driver already has internet; one
        // without a driver, or with a problem, is the reason for this whole step.
        var noDriver = run.Results
            .Where(r => NetworkAdapters.IsNetworkAdapter(r.Device) && r.Status != DeviceStatus.UpdateAvailable && !r.CatalogPending
                && (r.Device.Driver is null || r.Device.ProblemCode is > 0))
            .Select(r => r.Device.DisplayName)
            .ToList();
        OfflineNetworkBar.Message = Strings.Format("Offline_NoNetworkDriver", string.Join(", ", noDriver));
        OfflineNetworkBar.IsOpen = noDriver.Count > 0;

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
        OfflineFooter.Visibility = _offlineRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateOfflineTotal();
    }

    private void ClearOfflineList()
    {
        _offline = null;
        _offlineRows = [];
        OfflineList.ItemsSource = null;
        OfflineFooter.Visibility = Visibility.Collapsed;
        OfflineNoteBar.IsOpen = false;
        OfflineNetworkBar.IsOpen = false;
        OfflineResultBar.IsOpen = false;
        OfflineLogView.Visibility = Visibility.Collapsed;
    }

    private void UpdateOfflineTotal()
    {
        var chosen = _offlineRows.Where(r => r.Selected == true && r.CanSelect).ToList();
        long known = chosen.Sum(r => r.Check.Best!.Candidate.SizeBytes ?? 0);
        bool someUnknown = chosen.Any(r => r.Check.Best!.Candidate.SizeBytes is null);
        string size = StoreCleanup.FormatSize(known, CultureInfo.CurrentCulture);
        OfflineTotalText.Text = Strings.Format(someUnknown ? "Offline_TotalAtLeast" : "Offline_Total", chosen.Count, size);
        OfflineDownloadButton.IsEnabled = !OfflineBusy && chosen.Count > 0;
    }

    private void ShowOfflineResult(InfoBarSeverity severity, string title, string message)
    {
        OfflineResultBar.Severity = severity;
        OfflineResultBar.Title = title;
        OfflineResultBar.Message = message;
        OfflineResultBar.IsOpen = true;
    }

    /// <summary>The offline folder for the folder the user picks, or null when the dialog was cancelled.</summary>
    private async Task<string?> PickOfflineFolderAsync(string titleKey)
    {
        // WHY this picker: the older Windows.Storage.Pickers one does not open in an app running as administrator.
        var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
        {
            Title = Strings.Get(titleKey),
            SuggestedStartLocation = PickerLocationId.ComputerFolder,
        };
        try
        {
            return await picker.PickSingleFolderAsync() is { Path: { Length: > 0 } picked } ? OfflineDrivers.Resolve(picked) : null;
        }
        catch (Exception ex)
        {
            // WHY every exception: called from async void handlers; a picker that can't open must not end the app.
            ShowOfflineResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), ex.Message);
            return null;
        }
    }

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
