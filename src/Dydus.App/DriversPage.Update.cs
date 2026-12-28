using System.Collections.ObjectModel;
using System.Globalization;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The update run: confirm, restore point question, progress per package, summary, restart.</summary>
public sealed partial class DriversPage
{
    private readonly ObservableCollection<UpdateItem> _items = [];
    private bool _restorePointSettled;

    /// <summary>The user chose to install without a restore point in the last run.</summary>
    private bool _withoutRestorePoint;

    /// <summary>The run in numbers, from its start until its result is shown.</summary>
    private RunProgress? _run;
    private readonly DispatcherQueueTimer _runTimer;

    /// <summary>The rows of the graphics cards in the run, by their device.</summary>
    private readonly Dictionary<string, int> _cardRows = new(StringComparer.OrdinalIgnoreCase);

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

    private async void OnUpdateClick(object sender, RoutedEventArgs e) => await InstallTickedAsync(after: null);

    /// <summary>Asks, then installs what is ticked.</summary>
    /// <param name="after">
    /// Set after a restart the user clicked in DYDUŚ: the rest goes in without another question, as it was chosen before.
    /// </param>
    /// <returns>A run was made, whatever came of it.</returns>
    private async Task<bool> InstallTickedAsync(RestartSummary? after)
    {
        using var hold = HoldAnswer();

        // WHY before the ticks are read: what is read here is what gets installed.
        await (Graphics?.OptionsRead ?? Task.CompletedTask);
        if (_results is not { } results)
        {
            return false;
        }

        var ids = Rows.Where(r => r.IsSelected && r.Check is not null).Select(r => r.Check!.Device.InstanceId).ToList();
        List<GpuCheck> chosenCards = [.. CardRows.Where(r => r.IsSelected).Select(r => r.Card!)];
        if (ids.Count + chosenCards.Count == 0 || Dialogs.AnyOpen)
        {
            return false;
        }

        // Named devices: storage controllers the user ticked one by one are included. Offers that would change another
        // device too are left out again here; their rows have no checkbox, so this only matters if the list changes in between.
        var plan = UpdatePlanner.Plan(results.Run, results.Dump.Devices, ids);
        bool onlyMissing = _onlyMissing;
        IReadOnlyList<CardPlan> cards = [.. chosenCards.Select(c => new CardPlan(c, AppConfig.Settings.OptionsFor(c.Gpu.Vendor)))];
        if (plan.Items.Count + cards.Count == 0)
        {
            return false;
        }

        if ((after is null ? await ConfirmAsync(plan.Items, cards) : AfterRun.Nothing) is not { } atTheEnd)
        {
            return false;
        }

        CloseOldMessages();
        IDisposable? runLock;
        try
        {
            runLock = EngineCalls.Current.TakeRunLock();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // WHY catch: the work folder is refused when it can't be trusted, and an exception here would end the app.
            ShowRunError(Fault.Of("Fault_NothingInstalled", ex));
            return false;
        }

        using var _ = runLock;
        if (runLock is null)
        {
            ShowRunError(new Fault(Strings.Get("Error_LockHeld")));
            return false;
        }

        if (EngineCalls.Current.OpenHistory(out Exception? historyError) is not { } history)
        {
            ShowRunError(Fault.Of("Error_History", historyError));
            return false;
        }

        // WHY last, right before the run: cancelled or refused above, the remaining devices are still checked later.
        // Now the update run needs the catalog itself (download lookups), so the background check stops; the plan is
        // already fixed.
        if (!await TakeOverAsync())
        {
            return false;
        }

        // WHY again: a background round may have added to the results while the question was open.
        results = _results ?? results;
        var folder = results.Source == ResultSource.Folder ? _folder : null;
        var pack = results.Source == ResultSource.AcerPack ? _acerPack : null;
        var run = new RunProgress(plan.Items, cards, downloads: folder is null && pack is null);
        StartUpdateView(plan.Items, cards, run);
        var runLog = new RunLog(LogKind.Update, DateTimeOffset.UtcNow);
        UpdateLog.Attach(runLog);
        foreach (var item in plan.Items)
        {
            runLog.Line($"Planned: {LogLines.Planned(item)}");
        }

        foreach (var card in cards)
        {
            runLog.Line($"Planned: {LogLines.Planned(card)}");
        }

        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        UpdateOutcome outcome;
        _updating = true;
        Activity.Updating = true;
        try
        {
            var options = new UpdateOptions(SkipRestorePoint: after?.Note.WithoutRestorePoint == true, AskWhenRestoreOff: AskRestoreOffAsync);
            var progress = new Progress<UpdateEvent>(e =>
            {
                if (LogLines.Event(e) is { } line)
                {
                    runLog.Line(line);
                }

                run.Add(e);
                OnUpdateEvent(e);

                // WHY not for bytes: they come many times a second, and the timer shows them.
                if (e is not (DownloadProgressed or CopyProgressed))
                {
                    ShowRun();
                }
            });
            outcome = await Task.Run(
                () => folder is not null
                    ? folder.Install(plan.Items, cards, results.Platform, history, options, progress, runLog.Line, cancel.Token)
                    : EngineCalls.Current.Update(plan.Items, cards, new FollowUp(results.Run, results.Dump, AppConfig.Settings, onlyMissing), pack, results.Platform, history, options, progress, runLog.Line, cancel.Token),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            // WHY every exception: this is an async void handler, so anything escaping it ends the app mid-run.
            AppLogs.SaveFailure(runLog, ex.Message, run);
            foreach (var item in _items)
            {
                item.Stop();
            }

            ShowRunError(Fault.Of("Fault_InstallStopped", ex));
            UpdateTitle.Text = Strings.Get("Gpu_RunFailed");
            UpdateStatus.Text = "";
            ShowSummaryButtons(rebootRequired: false, ended: false);
            return true;
        }
        finally
        {
            _cancel = null;
            _run = null;
            _runTimer.Stop();
            _updating = false;
            Activity.Updating = false;
        }

        // WHY saved before anything else is shown: the summary's "Show log" opens the file.
        AppLogs.Save(runLog, outcome, run);
        UpdateStatus.Text = Strings.Get("Update_Finishing");
        if (cards.Count > 0)
        {
            await MakeGraphics().TakeOverAsync(folder is null ? cards : [], outcome, history.Current);
        }

        await UpdateResultsAsync(results, outcome, history.Current);
        if (_results is { Source: ResultSource.AcerPack } left && !left.Run.Results.Any(r => r.Status == DeviceStatus.UpdateAvailable))
        {
            // Nothing in the unpacked pack can be installed any more.
            DiscardAcerPack();
        }

        // WHY not after a stopped run or one from a folder: the user did not want the rest, or not from the internet.
        var leftOut = outcome.Stop == UpdateStop.Completed && results.Source == ResultSource.Scan ? LeftOut() : null;
        bool withoutPoint = _withoutRestorePoint || after?.Note.WithoutRestorePoint == true;
        bool Remember(IReadOnlyCollection<string>? ids) => EngineCalls.Current.RememberForRestart(ids, withoutPoint, onlyMissing);
        bool goesOn = await Task.Run(() => Remember(results.WaitsForWindowsUpdate ? null : leftOut));
        ShowSummary(outcome, history.Current, runLog.Path, goesOn);
        if (after is not null && DoneCount(after) is > 0 and var before)
        {
            UpdateStatus.Text = string.Join(" ", new[] { Strings.Format("Restarted_Before", before), UpdateStatus.Text }.Where(t => t.Length > 0));
        }

        _goOn = results.WaitsForWindowsUpdate && leftOut is not null ? GoOnOnceAnswered(leftOut, outcome, history.Current, Remember) : null;

        // WHY released here, and in this order: this run has ended, and both the note for the restart and the restart itself are refused
        // while a run holds the lock.
        runLock.Dispose();
        hold.Dispose();
        if (RunDialogs.IsDue(atTheEnd, outcome))
        {
            await RunDialogs.CountdownAsync(this, atTheEnd, ShowRunError);
        }

        return true;
    }

    /// <summary>The confirm dialog. Null when the user cancelled, otherwise what to do after the run.</summary>
    private async Task<AfterRun?> ConfirmAsync(IReadOnlyList<DeviceUpdateCheck> items, IReadOnlyList<CardPlan> cards)
    {
        var content = new StackPanel { Spacing = 12, MaxWidth = 520 };

        // WHY versions and source per driver: the user sees exactly what goes in and where it comes from before
        // agreeing, not only device names.
        var list = new StackPanel { Spacing = 8 };
        void Add(string name, string text) => list.Children.Add(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] },
                new TextBlock
                {
                    Text = text,
                    TextWrapping = TextWrapping.Wrap,
                    Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"],
                },
            },
        });

        // WHY the cards first: they are the biggest change, and further down the list hides them.
        foreach (var card in cards)
        {
            string what = Strings.Format("Confirm_Item", GpuRow.VersionOf(card.Check), card.Check.Offer!.Name, card.Check.Offer.DownloadFrom);
            Add(GpuRow.CardName(card.Check.Gpu), MakeGraphics().AboutInstall(card, [.. cards.Select(c => c.Check)], _results is { } shown ? CardsOfFolder(shown) : null) is { Length: > 0 } about ? $"{what}\n{about}" : what);
        }

        foreach (var item in items)
        {
            var offer = item.Best!.Candidate;
            Add(
                DeviceText.NameOf(item.Device, offer).Name,
                item.AddonNames is { } addons
                    ? Strings.Format("Confirm_Addon", addons, offer.Source)
                    : Strings.Format("Confirm_Item", item.Device.Driver?.Version ?? Strings.Get("Row_None"), offer.Version, offer.Source)
                        + (item.ReplacesGeneric ? "\n" + Strings.Get("Row_MakersDriver") : ""));
        }

        // WHY this height: it ends in the middle of the sixth driver, so it shows that the list goes on.
        content.Children.Add(Text(DownloadText([.. items], [.. cards.Select(c => c.Check)])));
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

        var (choice, chosen) = RunDialogs.AfterRunChoice();
        content.Children.Add(choice);

        var dialog = Dialog(
            Strings.Count("Confirm_Title", items.Count + cards.Count),
            content,
            primary: Strings.Get("Confirm_Install"),
            secondary: null,
            close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        Dialogs.AddBattery(dialog);
        return await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary ? chosen() : null;
    }

    /// <summary>Called by the engine from a worker thread when System Restore is off.</summary>
    private Task<RestorePointChoice> AskRestoreOffAsync(bool byPolicy, CancellationToken ct) =>
        RunDialogs.AskRestoreOffAsync(this, text => RestorePointText.Text = text, byPolicy, ct);

    private void StartUpdateView(IReadOnlyList<DeviceUpdateCheck> items, IReadOnlyList<CardPlan> cards, RunProgress run)
    {
        _continueTimer.Stop();
        _summary = null;
        _items.Clear();
        _cardRows.Clear();
        foreach (var item in items)
        {
            _items.Add(UpdateItem.From(item));
        }

        foreach (var card in cards)
        {
            _cardRows[card.Check.Gpu.Device.InstanceId] = _items.Count;
            _items.Add(UpdateItem.From(card.Check));
        }

        UpdateList.Show(_items);
        UpdateList.Visibility = Visibility.Visible;
        ShowUpdateLog(false);
        SummaryList.Visibility = Visibility.Collapsed;
        RestorePointText.Text = "";
        _restorePointSettled = false;
        _withoutRestorePoint = false;
        StopButton.Visibility = Visibility.Visible;
        StopButton.IsEnabled = true;
        RestartButton.Visibility = Visibility.Collapsed;
        DoneButton.Visibility = Visibility.Collapsed;
        RescanButton.Visibility = Visibility.Collapsed;
        _run = run;
        ShowRun();
        _runTimer.Start();
        Show(UpdatePanel);
        FocusOn(StopButton);
    }

    /// <summary>The run's numbers: the bar, what it is doing, and the time in the rows that are being installed.</summary>
    private void ShowRun()
    {
        if (_run?.Read() is not { } now)
        {
            return;
        }

        UpdateTitle.Text = Strings.Count("Update_Title", now.Count);
        UpdateProgress.Show(now);
        foreach (int row in now.Installing)
        {
            _items[row].Installing(now.InstallTime, _cardRows.ContainsValue(row));
        }

        // WHY the check of the button: after "Stop" the line says that the run is stopping.
        if (StopButton.IsEnabled || now.Phase == RunPhase.Ending)
        {
            UpdateStatus.Text = RunText.Status(now, row => _items[row].Name, _run.Downloads);
        }
    }

    private void OnUpdateEvent(UpdateEvent e)
    {
        switch (e)
        {
            case DownloadStarted d:
                _items[d.Index].Busy("Downloading");
                break;
            case DownloadProgressed p:
                _items[p.Index].Downloading(p.Progress);
                break;
            case DownloadFinished f:
                _items[f.Index].Wait("Downloaded");
                break;
            case DownloadJoined j:
                _items[j.Index].Wait("SameFile");
                break;
            case NotGoingIn n:
                _items[n.Index].Skip();
                break;
            case CopyStarted c:
                _items[c.Index].Busy("Copying", "FromFolder");
                break;
            case CopyProgressed c:
                _items[c.Index].Copying(c.Bytes, c.Total);
                break;
            case CopyFinished c:
                _items[c.Index].Wait("Copied");
                break;
            case VerifyStarted v:
                _items[v.Index].Busy("Checking", "Signature");
                break;
            case PackageVerified v:
                _items[v.Index].Wait("Ready");
                break;
            case GpuPackageExtracting x when CardRow(x.Device) is { } card:
                _items[card].Busy("Unpacking");
                break;
            case WaitingForDownloads w:
                _items[w.Index].WaitBecause("OtherDownloads", Strings.Get("Item_WaitingForDownloads"));
                break;
            case CatalogBusyWait q:
                // WHY no bar: nothing happens to it until then.
                _items[q.Index].Wait("Catalog", RunText.CatalogUntil(q.Wait));
                break;
            case InstallStarted s:
                BringIntoView(s.Index);
                break;
            case GpuInstallStarted s when CardRow(s.Device) is { } card:
                BringIntoView(card);
                break;
            case WaitingForDevices w:
                foreach (int row in w.Indices)
                {
                    _items[row].Wait("Device");
                }

                break;
            case MoreFound m:
                foreach (var item in m.Items)
                {
                    _items.Add(UpdateItem.From(item));
                }

                break;
            case EntryRecorded r:
                if (r.Index == _items.Count)
                {
                    _items.Add(UpdateItem.From(r.Entry));
                }

                _items[r.Index].Done(r.Entry);
                break;
            case RunEnding:
                // Nothing goes in any more, so there is nothing left to stop.
                StopButton.IsEnabled = false;
                break;
            case RestorePointStarted or RestorePointOff or RestorePointTurningOn or RestorePointReady or RestorePointReused or RestorePointSkipped:
                _withoutRestorePoint |= e is RestorePointSkipped;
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

    private int? CardRow(Device device) => _cardRows.TryGetValue(device.InstanceId, out int row) ? row : null;

    private void BringIntoView(int index) => UpdateList.BringIntoView(index);

    private void OnUpdateLogClick(object sender, RoutedEventArgs e) => ShowUpdateLog(!UpdateLog.IsOpen);

    /// <summary>The run's log in place of its list, or the list again.</summary>
    private void ShowUpdateLog(bool show)
    {
        UpdateScroll.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        UpdateLogButton.Content = Strings.Get(show ? "Log_HideLive" : "Log_ShowLive");
        if (show)
        {
            UpdateLog.Open();
        }
        else
        {
            UpdateLog.Close();
        }
    }

    /// <summary>
    /// After a run: what failed first, then what needs a look, then the graphics card that still waits, then what is in.
    /// WHY in this order: seven green rows on top hide the one the user has to do something about.
    /// </summary>
    private void ShowSummary(UpdateOutcome outcome, InstallHistory history, string? logPath, bool goesOn)
    {
        UpdateTitle.Text = RunText.Headline(outcome);
        UpdateStatus.Text = RunText.NextStep(outcome, goesOn);
        if (!_restorePointSettled)
        {
            // The run ended before a restore point was made (cancelled, or System Restore unavailable).
            RestorePointText.Text = Strings.Get("RestorePoint_None");
        }

        _summary = new RunSummary(outcome, history, logPath);
        FillSummary();
        UpdateList.Visibility = Visibility.Collapsed;
        SummaryList.Visibility = Visibility.Visible;

        // WHY: the summary says what failed and what to do about it, and it stands where the log does.
        ShowUpdateLog(false);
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

        var rows = summary.Outcome.Entries.Select((entry, i) => SummaryOf(i < _items.Count ? _items[i].Name : UpdateItem.From(entry).Name, entry, summary)).ToList();
        var tried = summary.Outcome.Entries.Select(e => e.DeviceInstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var installed = rows.Where(r => r.Mark == RunMark.Installed).ToList();

        // WHY none after an offline folder: the button of these rows downloads the driver, and the PC may have no internet.
        var cards = (_results is { } results && CardsOfFolder(results) is null ? results.Run.Gpus : []).Select(g => Graphics?.CheckOf(g.Device)).Where(c => c is { HasUpdate: true } && !tried.Contains(c.Gpu.Device.InstanceId)).Select(c =>
        {
            var card = WaitingCard(c!, null);
            return new SummaryRow(RunMark.Card, card.Name, Strings.Format("Summary_CardWaits", c!.Offer!.Version)) { Button = card.Button, IsMain = card.IsMain, Clicked = card.Clicked };
        });
        List<SummaryRow> top = [.. rows.Where(r => r.Mark == RunMark.Failed), .. rows.Where(r => r.Mark == RunMark.Problem), .. cards, .. rows.Where(r => r.Mark == RunMark.Unchanged)];
        if (top.Count > 0)
        {
            top[0].Line = default;
        }

        SummaryTop.ItemsSource = top;
        SummaryTopPanel.Visibility = top.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SummaryInstalled.ItemsSource = installed;
        SummaryInstalledPanel.Visibility = installed.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SummaryInstalledCount.Text = installed.Count.ToString(CultureInfo.CurrentCulture);
    }

    private SummaryRow SummaryOf(string name, HistoryEntry entry, RunSummary summary)
    {
        if (summary.RolledBack.Contains(entry.Id))
        {
            return new SummaryRow(RunMark.Unchanged, name, Strings.Get("Result_RolledBack"));
        }

        var mark = RunMarks.Of(entry);
        if (entry.Option is not null)
        {
            return new SummaryRow(mark, name, UpdateItem.StatusOf(entry));
        }

        if (mark == RunMark.Installed)
        {
            string version = entry.Addon ?? entry.New.Release ?? entry.New.Version ?? "?";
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
        Activity.RestartDue |= outcome.RebootRequired;
        IReadOnlyList<HistoryEntry> entries = [outcome.Entry, .. outcome.Others];
        foreach (var entry in entries)
        {
            _summary?.RolledBack.Add(entry.Source[Rollback.SourcePrefix.Length..]);
        }

        FillSummary();
        using var hold = HoldAnswer();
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

        var history = entries.Aggregate(results.History, (all, entry) => all?.Add(entry));
        if (CardsOfFolder(results) is { } cards && history is not null)
        {
            _folder = _folder! with { Cards = GpuChecker.AfterRun(cards, [], entries, now, history) };
        }

        _results = results with
        {
            Run = RunAftermath.Apply(results.Run, entries, now),
            Dump = results.Dump with { Devices = now ?? results.Dump.Devices },
            History = history,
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
        UpdateProgress.End();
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
        Activity.RestartDue |= outcome.RebootRequired;
        var entries = outcome.Entries;
        var now = await ScanNowAsync();
        var failed = entries
            .Where(e => RunMarks.Of(e) == RunMark.Failed)
            .GroupBy(e => e.DeviceInstanceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        _ticksAfterRun = CurrentTicks().Where(t => !failed.ContainsKey(t.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);
        if (CardsOfFolder(results) is { } cards)
        {
            _folder = _folder! with { Cards = GpuChecker.AfterRun(cards, [], entries, now, history) };
        }

        _results = results with
        {
            Run = RunAftermath.Apply(results.Run, outcome, now),
            Dump = results.Dump with { Devices = now ?? results.Dump.Devices },
            History = history,
            AfterRun = true,
            Failed = failed,
            NewDevices = now is null ? 0 : RunAftermath.NewDevices([.. results.Dump.Devices, .. outcome.LookedUp.Select(r => r.Device)], now),
            FoundLater = 0,
            CameLate = new HashSet<string>(),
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

    private void OnRestartClick(object sender, RoutedEventArgs e) => RunDialogs.Restart(this, ShowRunError);

    /// <summary>An error during or around a run; stays on the current panel (unlike <see cref="ShowError"/>).</summary>
    private void ShowRunError(Fault fault) => fault.ShowIn(ErrorBar, ErrorDetails);

    private void ShowWarning(string message)
    {
        WarningBar.Message = message;
        WarningBar.IsOpen = true;
    }

    private ContentDialog Dialog(string title, object content, string? primary, string? secondary, string close) =>
        Dialogs.Create(XamlRoot, title, content, primary, secondary, close);

    private static TextBlock Text(string text) => Dialogs.Text(text);
}
