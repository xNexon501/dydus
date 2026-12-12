using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The update run: confirm, restore point question, progress per package, summary, restart.</summary>
public sealed partial class DriversPage
{
    private List<UpdateItem> _items = [];
    private bool _restorePointSettled;
    private int _installing = -1;

    /// <summary>An update run of this tab is going (not one of the Graphics card tab).</summary>
    private bool _updating;

    private async void OnUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_results is not { } results)
        {
            return;
        }

        var ids = Rows.Where(r => r.IsSelected && r.Check is not null).Select(r => r.Check!.Device.InstanceId).ToList();
        if (ids.Count == 0)
        {
            return;
        }

        // Named devices: storage controllers the user ticked one by one are included. Shared-ID offers are left out
        // again here; their rows have no checkbox, so this only matters if the list changes in between.
        var plan = UpdatePlanner.Plan(results.Run, results.Dump.Devices, ids);
        if (plan.Items.Count == 0)
        {
            return;
        }

        if (await ConfirmAsync(plan.Items) is not { } autoRestart)
        {
            return;
        }

        ErrorBar.IsOpen = false;
        ReportBar.IsOpen = false;
        FileStream? runLock;
        try
        {
            runLock = EngineCalls.Current.TakeRunLock();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // WHY catch: the work folder is refused when it can't be trusted, and an exception here would end the app.
            ShowRunError(ex.Message);
            return;
        }

        using var _ = runLock;
        if (runLock is null)
        {
            ShowRunError(Strings.Get("Error_LockHeld"));
            return;
        }

        if (EngineCalls.Current.OpenHistory(out string? historyError) is not { } history)
        {
            ShowRunError(Strings.Format("Error_History", historyError ?? ""));
            return;
        }

        // WHY last, right before the run: cancelled or refused above, the remaining devices are still checked later.
        // Now the update run needs the catalog itself (download lookups), so the background check stops; the plan is
        // already fixed.
        if (!await TakeOverAsync())
        {
            return;
        }

        StartUpdateView(plan.Items);
        var runLog = new RunLog(LogKind.Update, DateTimeOffset.UtcNow);
        UpdateLog.Attach(runLog);
        foreach (var item in plan.Items)
        {
            runLog.Line($"Planned: {LogLines.Planned(item)}");
        }

        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        UpdateOutcome outcome;
        _updating = true;
        Activity.Updating = true;
        try
        {
            var options = new UpdateOptions(AskWhenRestoreOff: AskRestoreOffAsync);
            var progress = new Progress<UpdateEvent>(e =>
            {
                if (LogLines.Event(e) is { } line)
                {
                    runLog.Line(line);
                }

                OnUpdateEvent(e);
            });
            var pack = _acerPack;
            var folder = _folder is { } opened && ReferenceEquals(opened.Run, results.Run) ? opened : null;
            outcome = await Task.Run(
                () => folder is not null
                    ? folder.Install(plan.Items, results.Platform, history, options, progress, runLog.Line, cancel.Token)
                    : EngineCalls.Current.Update(plan.Items, pack, results.Platform, history, options, progress, runLog.Line, cancel.Token),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            // WHY every exception: this is an async void handler, so anything escaping it ends the app mid-run.
            AppLogs.SaveFailure(runLog, ex.Message);
            ShowRunError(ex.Message);
            ShowSummaryButtons(rebootRequired: false);
            return;
        }
        finally
        {
            _cancel = null;
            _updating = false;
            Activity.Updating = false;

            // WHY now: what was installed is in the driver store; the run view offers only "Scan again" from here.
            DiscardAcerPack();
            _folder = null;
        }

        AppLogs.Save(runLog, outcome);
        ShowSummary(outcome);
        if (autoRestart && outcome.RebootRequired && !Activity.CloseWhenDone)
        {
            // WHY released here: the restart is refused while a run holds the lock, and this run has ended.
            runLock.Dispose();
            await RunDialogs.CountdownRestartAsync(this, ShowRunError);
        }
    }

    /// <summary>The confirm dialog. Null when the user cancelled, otherwise whether to restart automatically.</summary>
    private async Task<bool?> ConfirmAsync(IReadOnlyList<DeviceUpdateCheck> items)
    {
        const int Listed = 8;
        var content = new StackPanel { Spacing = 12, MaxWidth = 520 };

        // WHY versions and source per driver: the user sees exactly what goes in and where it comes from before
        // agreeing, not only device names.
        var list = new StackPanel { Spacing = 8 };
        foreach (var item in items.Take(Listed))
        {
            var offer = item.Best!.Candidate;
            string installed = item.Device.Driver?.Version ?? Strings.Get("Row_NoDriver");
            list.Children.Add(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = item.Device.DisplayName, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] },
                    new TextBlock
                    {
                        Text = item.AddonNames is { } addons
                            ? Strings.Format("Confirm_Addon", addons, offer.Source)
                            : Strings.Format("Confirm_Item", installed, offer.Version, offer.Source),
                        TextWrapping = TextWrapping.Wrap,
                        Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                        Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                    },
                },
            });
        }

        if (items.Count > Listed)
        {
            list.Children.Add(Text(Strings.Format("Confirm_More", items.Count - Listed)));
        }

        content.Children.Add(new ScrollViewer { Content = list, MaxHeight = 300 });
        content.Children.Add(Text(Strings.Get("Confirm_Body")));
        if (items.Any(i => i.ManualOnly))
        {
            // WHY a warning: a storage controller driver that doesn't work can stop Windows from booting.
            content.Children.Add(new InfoBar
            {
                Severity = InfoBarSeverity.Warning,
                IsOpen = true,
                IsClosable = false,
                Message = Strings.Get("Confirm_StorageWarning"),
            });
        }

        var restart = new CheckBox { Content = Strings.Get("Confirm_AutoRestart"), IsChecked = false };
        content.Children.Add(restart);

        var dialog = Dialog(
            Strings.Format("Confirm_Title", items.Count),
            content,
            primary: Strings.Get("Confirm_Install"),
            secondary: null,
            close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        return await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary ? restart.IsChecked == true : null;
    }

    /// <summary>Called by the engine from a worker thread when System Restore is off.</summary>
    private Task<RestorePointChoice> AskRestoreOffAsync(bool byPolicy, CancellationToken ct) =>
        RunDialogs.AskRestoreOffAsync(this, text => RestorePointText.Text = text, byPolicy, ct);

    private void StartUpdateView(IReadOnlyList<DeviceUpdateCheck> items)
    {
        _quotaTimer.Stop();
        _items = [.. items.Select(UpdateItem.From)];
        UpdateList.ItemsSource = _items;
        UpdateTitle.Text = Strings.Format("Update_Title", items.Count);
        UpdateStatus.Text = Strings.Get("Update_Starting");
        RestorePointText.Text = "";
        _restorePointSettled = false;
        _installing = -1;
        UpdateProgress.Visibility = Visibility.Visible;
        UpdateProgress.Maximum = items.Count;
        UpdateProgress.Value = 0;
        StopButton.Visibility = Visibility.Visible;
        StopButton.IsEnabled = true;
        RestartButton.Visibility = Visibility.Collapsed;
        DoneButton.Visibility = Visibility.Collapsed;
        Show(UpdatePanel);
    }

    private void OnUpdateEvent(UpdateEvent e)
    {
        switch (e)
        {
            case DownloadStarted d:
                _items[d.Index].Busy(Strings.Get("Item_Downloading"));
                break;
            case DownloadProgressed p:
                _items[p.Index].Downloading(p.Progress);
                break;
            case DownloadFinished f:
                _items[f.Index].IsBusy = false;
                _items[f.Index].Status = Strings.Get("Item_Downloaded");
                break;
            case CopyStarted c:
                _items[c.Index].Busy(Strings.Get("Item_Copying"));
                break;
            case CopyFinished c:
                _items[c.Index].IsBusy = false;
                _items[c.Index].Status = Strings.Get("Item_Copied");
                break;
            case VerifyStarted v:
                _items[v.Index].Busy(Strings.Get("Item_Verifying"));
                break;
            case WaitingForDownloads w:
                _items[w.Index].Busy(Strings.Get("Item_WaitingForDownloads"));
                break;
            case CatalogQuotaWait q:
                _items[q.Index].Busy(RunText.CatalogWait(q.Wait));
                break;
            case InstallStarted s:
                _items[s.Index].Busy(Strings.Get("Item_Installing"));
                UpdateStatus.Text = Strings.Format("Update_Installing", s.Device.DisplayName);
                _installing = s.Index;
                break;
            case EntryRecorded r:
                _items[r.Index].Done(r.Entry);
                UpdateProgress.Value = Math.Min(UpdateProgress.Maximum, UpdateProgress.Value + 1);

                // WHY: "Installing X..." must not stay up once X is done; a disabled Stop means "Stopping..." is shown.
                if (r.Index == _installing && StopButton.IsEnabled)
                {
                    UpdateStatus.Text = Strings.Get("Update_Working");
                }

                break;
            case RestorePointStarted or RestorePointOff or RestorePointTurningOn or RestorePointReady or RestorePointReused or RestorePointSkipped:
                RestorePointText.Text = RunText.RestorePoint(e, out bool settled) ?? "";
                _restorePointSettled |= settled;
                break;
            case RestorePointNotClosed:
                ShowWarning(Strings.Get("Warning_RestorePointNotClosed"));
                break;
            case WorkFolderNotDeleted w:
                ShowWarning(Strings.Format("Warning_WorkFolder", w.Path, w.Error));
                break;
        }
    }

    private void ShowSummary(UpdateOutcome outcome)
    {
        (UpdateTitle.Text, UpdateStatus.Text) = RunText.Summary(outcome);
        if (!_restorePointSettled)
        {
            // The run ended before a restore point was made (cancelled, or System Restore unavailable).
            RestorePointText.Text = Strings.Get("RestorePoint_None");
        }

        ShowSummaryButtons(outcome.RebootRequired);
    }

    private void ShowSummaryButtons(bool rebootRequired)
    {
        UpdateProgress.Visibility = Visibility.Collapsed;
        StopButton.Visibility = Visibility.Collapsed;
        RestartButton.Visibility = rebootRequired ? Visibility.Visible : Visibility.Collapsed;
        DoneButton.Visibility = Visibility.Visible;
    }

    private void OnStopClick(object sender, RoutedEventArgs e) => StopUpdate();

    /// <summary>Same as "Stop": downloads stop, the current install finishes, the rest is recorded as cancelled.</summary>
    internal void StopUpdate()
    {
        StopButton.IsEnabled = false;
        UpdateStatus.Text = Strings.Get("Update_Stopping");
        _cancel?.Cancel();
    }

    private void OnRestartClick(object sender, RoutedEventArgs e) => RunDialogs.Restart(ShowRunError);

    /// <summary>An error during or around a run; stays on the current panel (unlike <see cref="ShowError"/>).</summary>
    private void ShowRunError(string message)
    {
        ErrorBar.Title = Strings.Get("Error_Title");
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }

    private void ShowWarning(string message)
    {
        WarningBar.Message = message;
        WarningBar.IsOpen = true;
    }

    private ContentDialog Dialog(string title, object content, string? primary, string? secondary, string close) =>
        Dialogs.Create(XamlRoot, title, content, primary, secondary, close);

    private static TextBlock Text(string text) => Dialogs.Text(text);
}
