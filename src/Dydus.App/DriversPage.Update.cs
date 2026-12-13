using System.Globalization;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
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

    /// <summary>The ticks to show after the last run, see <see cref="UpdateResultsAsync"/>.</summary>
    private IReadOnlyDictionary<string, bool>? _ticksAfterRun;

    /// <summary>The last run, for its summary; null while one runs or before the first.</summary>
    private RunSummary? _summary;

    /// <param name="History">The history right after the run.</param>
    private sealed record RunSummary(UpdateOutcome Outcome, InstallHistory History, string? LogPath)
    {
        /// <summary>IDs of the run's entries whose previous driver was put back since.</summary>
        public HashSet<string> RolledBack { get; } = new(StringComparer.Ordinal);
    }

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

        CloseOldMessages();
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

        // WHY again: a background round may have added to the results while the question was open.
        results = _results ?? results;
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
            var pack = results.Source == ResultSource.AcerPack ? _acerPack : null;
            var folder = results.Source == ResultSource.Folder ? _folder : null;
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
            UpdateTitle.Text = Strings.Get("Gpu_RunFailed");
            UpdateStatus.Text = "";
            ShowSummaryButtons(rebootRequired: false, ended: false);
            return;
        }
        finally
        {
            _cancel = null;
            _updating = false;
            Activity.Updating = false;
        }

        // WHY saved before anything else is shown: the summary's "Show log" opens the file.
        AppLogs.Save(runLog, outcome);
        UpdateStatus.Text = Strings.Get("Update_Finishing");
        await UpdateResultsAsync(results, outcome, history.Current);
        if (_results is { Source: ResultSource.AcerPack } left && !left.Run.Results.Any(r => r.Status == DeviceStatus.UpdateAvailable))
        {
            // Nothing in the unpacked pack can be installed any more.
            DiscardAcerPack();
        }

        ShowSummary(outcome, history.Current, runLog.Path);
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
        var content = new StackPanel { Spacing = 12, MaxWidth = 520 };

        // WHY versions and source per driver: the user sees exactly what goes in and where it comes from before
        // agreeing, not only device names.
        var list = new StackPanel { Spacing = 8 };
        foreach (var item in items)
        {
            var offer = item.Best!.Candidate;
            string installed = item.Device.Driver?.Version ?? Strings.Get("Row_None");
            list.Children.Add(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = DeviceText.NameOf(item.Device, offer).Name, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] },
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

        // WHY this height: it ends in the middle of the sixth driver, so it shows that the list goes on.
        content.Children.Add(Text(SelectedText(items)));
        content.Children.Add(new ScrollViewer { Content = list, MaxHeight = 246, Padding = new Thickness(0, 0, 16, 0) });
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
            Strings.Count("Confirm_Title", items.Count),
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
        _summary = null;
        _items = [.. items.Select(UpdateItem.From)];
        UpdateList.ItemsSource = _items;
        UpdateList.Visibility = Visibility.Visible;
        SummaryList.Visibility = Visibility.Collapsed;
        UpdateTitle.Text = Strings.Count("Update_Title", items.Count);
        UpdateStatus.Text = Strings.Get("Update_Starting");
        RestorePointText.Text = "";
        _restorePointSettled = false;
        _installing = -1;
        UpdateProgress.Opacity = 1;
        UpdateProgress.Maximum = items.Count;
        UpdateProgress.Value = 0;
        StopButton.Visibility = Visibility.Visible;
        StopButton.IsEnabled = true;
        RestartButton.Visibility = Visibility.Collapsed;
        DoneButton.Visibility = Visibility.Collapsed;
        RescanButton.Visibility = Visibility.Collapsed;
        Show(UpdatePanel);
        FocusOn(StopButton);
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

                // WHY the check of the button: after "Stop" the line says that the run is stopping.
                if (StopButton.IsEnabled)
                {
                    UpdateStatus.Text = Strings.Format("Update_Installing", s.Index + 1, s.Count, _items[s.Index].Name);
                }

                _installing = s.Index;
                (UpdateList.ContainerFromIndex(s.Index) as FrameworkElement)?.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5 });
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

    /// <summary>
    /// After a run: what failed first, then what needs a look, then the graphics card that still waits, then what is in.
    /// WHY in this order: seven green rows on top hide the one the user has to do something about.
    /// </summary>
    private void ShowSummary(UpdateOutcome outcome, InstallHistory history, string? logPath)
    {
        UpdateTitle.Text = RunText.Headline(outcome);
        UpdateStatus.Text = RunText.NextStep(outcome);
        if (!_restorePointSettled)
        {
            // The run ended before a restore point was made (cancelled, or System Restore unavailable).
            RestorePointText.Text = Strings.Get("RestorePoint_None");
        }

        _summary = new RunSummary(outcome, history, logPath);
        FillSummary();
        UpdateList.Visibility = Visibility.Collapsed;
        SummaryList.Visibility = Visibility.Visible;
        UpdateScroll.ChangeView(null, 0, null, disableAnimation: true);
        ShowSummaryButtons(outcome.RebootRequired, ended: true);
    }

    /// <summary>Fills the summary's rows, again when a graphics card or a rollback on another tab changed them.</summary>
    private void FillSummary()
    {
        if (_summary is not { } summary)
        {
            return;
        }

        var rows = summary.Outcome.Entries.Select((entry, i) => SummaryOf(_items[i].Name, entry, summary)).ToList();
        var installed = rows.Where(r => r.Mark == RunMark.Installed).ToList();
        var cards = (_results?.Run.Gpus ?? []).Select(g => Graphics?.CheckOf(g.Device)).Where(c => c is { HasUpdate: true }).Select(c =>
        {
            var card = WaitingCard(c!, null);
            return new SummaryRow(RunMark.Card, card.Name, Strings.Format("Summary_CardWaits", c!.Offer!.Version)) { Button = card.Button, IsMain = card.IsMain, Clicked = card.Clicked };
        });
        SummaryTop.ItemsSource = rows.Where(r => r.Mark == RunMark.Failed)
            .Concat(rows.Where(r => r.Mark == RunMark.Problem))
            .Concat(cards)
            .Concat(rows.Where(r => r.Mark == RunMark.Unchanged))
            .ToList();
        SummaryInstalled.ItemsSource = installed;
        SummaryInstalledTitle.Visibility = installed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SummaryInstalledCount.Text = installed.Count.ToString(CultureInfo.CurrentCulture);
    }

    private SummaryRow SummaryOf(string name, HistoryEntry entry, RunSummary summary)
    {
        if (summary.RolledBack.Contains(entry.Id))
        {
            return new SummaryRow(RunMark.Unchanged, name, Strings.Get("Result_RolledBack"));
        }

        var mark = RunMarks.Of(entry);
        if (mark == RunMark.Installed)
        {
            string version = entry.Addon ?? entry.New.Version ?? "?";
            string text = entry.Result == InstallResult.RebootRequired ? Strings.Format("Summary_AfterRestart", version) : version;
            return new SummaryRow(mark, name, DeviceText.Reason(entry) is { } remark ? $"{text}. {remark}" : text);
        }

        string status = UpdateItem.StatusOf(entry);
        if (mark == RunMark.Problem && Rollback.CanRollBack(summary.History, entry))
        {
            return new SummaryRow(mark, name, status) { Button = Strings.Get("Summary_Restore"), Clicked = () => RestoreRequested?.Invoke(this, entry.Id) };
        }

        return mark == RunMark.Failed && summary.LogPath is { } path
            ? new SummaryRow(mark, name, status) { Button = Strings.Get("Summary_ShowLog"), Clicked = () => LogsLink.Show(path) }
            : new SummaryRow(mark, name, status);
    }

    /// <summary>The History tab put a previous driver back: the results and an open summary must not show the other one.</summary>
    internal async void OnRolledBack(RollbackOutcome outcome)
    {
        _summary?.RolledBack.Add(outcome.Entry.Source[Rollback.SourcePrefix.Length..]);
        FillSummary();
        if (_updating || _results is null || !await TakeOverAsync() || _results is not { } results)
        {
            return;
        }

        var now = await ScanNowAsync();

        // WHY compared: a scan that ended meanwhile has seen the device with its previous driver already.
        if (!ReferenceEquals(_results, results))
        {
            return;
        }

        _results = results with
        {
            Run = RunAftermath.Apply(results.Run, [outcome.Entry], now),
            Dump = results.Dump with { Devices = now ?? results.Dump.Devices },
            History = results.History?.Add(outcome.Entry),
            RestartNeeded = results.RestartNeeded || outcome.RebootRequired,
        };
        BuildList(CurrentTicks());
        if (ResultsPanel.Visibility == Visibility.Visible)
        {
            // The round that was stopped above goes on.
            ScheduleContinue(_results.Pending);
        }
    }

    /// <summary>The devices as they are now; null when they can't be read.</summary>
    private static async Task<IReadOnlyList<Device>?> ScanNowAsync()
    {
        try
        {
            return await Task.Run(EngineCalls.Current.Scan);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private void OnSummaryActionClick(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as SummaryRow)?.Clicked?.Invoke();

    /// <param name="ended">False when the run broke off with an error: what it changed is not known, so only a new scan helps.</param>
    private void ShowSummaryButtons(bool rebootRequired, bool ended)
    {
        UpdateProgress.Opacity = 0;
        StopButton.Visibility = Visibility.Collapsed;
        RestartButton.Visibility = rebootRequired ? Visibility.Visible : Visibility.Collapsed;
        DoneButton.Visibility = ended ? Visibility.Visible : Visibility.Collapsed;
        RescanButton.Visibility = ended ? Visibility.Collapsed : Visibility.Visible;

        // WHY never the restart button: the next Enter or Space would restart Windows.
        FocusOn(ended ? DoneButton : RescanButton);
    }

    /// <summary>"Done": the results again, without what was installed; what was not is still there to try again.</summary>
    private void OnDoneClick(object sender, RoutedEventArgs e)
    {
        if (_results is { } results && !IsChecking)
        {
            ShowResults(results, _ticksAfterRun);
        }
    }

    /// <summary>
    /// The shown check as it is after the run, without asking the sources again. What the user had not ticked stays
    /// unticked, what a stopped run did not get to stays ticked.
    /// </summary>
    private async Task UpdateResultsAsync(CheckResults results, UpdateOutcome outcome, InstallHistory history)
    {
        var entries = outcome.Entries;
        var now = await ScanNowAsync();
        var failed = entries
            .Where(e => RunMarks.Of(e) == RunMark.Failed)
            .GroupBy(e => e.DeviceInstanceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        _ticksAfterRun = CurrentTicks().Where(t => !failed.ContainsKey(t.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
        _results = results with
        {
            Run = RunAftermath.Apply(results.Run, entries, now),
            Dump = results.Dump with { Devices = now ?? results.Dump.Devices },
            History = history,
            AfterRun = true,
            Failed = failed,
            NewDevices = now is null ? 0 : RunAftermath.NewDevices(results.Dump.Devices, now),
            RestartNeeded = results.RestartNeeded || outcome.RebootRequired,
            FoundLater = 0,
        };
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
