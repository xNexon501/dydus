using System.Collections.ObjectModel;
using System.Globalization;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// The Graphics card tab: each GPU, what its vendor offers on the chosen channel, and the install of that package
/// (one card per run, display and HDMI audio driver only).
/// </summary>
public sealed partial class GpuPage : Page
{
    /// <summary>
    /// From this width on (the card's footer), the link fits next to the driver version and its explanation.
    /// </summary>
    private const double WideFooter = 660;

    /// <summary>The width of the check's title and buttons in the middle of the page.</summary>
    private const double CheckWidth = 520;

    private readonly ObservableCollection<UpdateItem> _runItems = [];
    private IReadOnlyList<GpuRow> _rows = [];
    private CancellationTokenSource? _checkCancel;
    private CancellationTokenSource? _runCancel;
    private readonly DispatcherQueueTimer _runTimer;

    /// <summary>The run in numbers, while one goes on.</summary>
    private RunProgress? _run;
    private bool _restorePointSettled;
    private bool _laptop;

    /// <summary>The makers whose driver waits for a restart of Windows.</summary>
    private IReadOnlyList<GpuVendor> _restartFirst = [];

    /// <summary>The options of a run without a driver that have no result yet, by their rows.</summary>
    private readonly Dictionary<GpuOption, UpdateItem> _waitingOptions = [];

    public GpuPage()
    {
        InitializeComponent();
        RunList.Show(_runItems);
        _runTimer = DispatcherQueue.CreateTimer();
        _runTimer.Interval = RunText.Tick;
        _runTimer.Tick += (_, _) => ShowRun();

        // An option ticked on one card can belong to the others too, and an undo in the history takes a tick away.
        AppConfig.Changed += (_, _) => ShowOptions();
        WindowsUpdateList.Changed += (_, _) =>
        {
            foreach (var row in _rows)
            {
                row.WindowsUpdateChanged();
            }
        };
    }

    /// <summary>The cards of the last check, as they are now; null before the first one.</summary>
    internal IReadOnlyList<GpuCheck>? Checks { get; private set; }

    /// <summary>The history right after the last install on this tab; null before one.</summary>
    internal InstallHistory? History { get; private set; }

    /// <summary>Raised when <see cref="Checks"/> changed, or an install started or ended.</summary>
    internal event EventHandler? Changed;

    /// <summary>"Open History" on a card that doesn't work with its newest driver.</summary>
    internal event EventHandler? OpenHistoryRequested;

    /// <summary>A card has a driver to install.</summary>
    internal bool HasWaiting => Checks?.Any(c => c.HasUpdate) == true;

    internal GpuCheck? CheckOf(Device device) =>
        Checks?.FirstOrDefault(c => string.Equals(c.Gpu.Device.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>An install from this tab is running.</summary>
    internal bool IsRunning { get; private set; }

    /// <summary>
    /// The last step of "Scan my PC" on the Drivers tab: checks the graphics cards among the scanned devices. Skipped while
    /// an install from this tab runs (its view stays until the user moves on).
    /// </summary>
    /// <param name="scanLog">Gets the check's lines. WHY no log of its own: a scan is one thing to the user, and two logs each time
    /// pushed the older ones out twice as fast.</param>
    /// <returns>False when a card could not be checked, or the check was stopped on this tab.</returns>
    internal async Task<bool> CheckFromScanAsync(IReadOnlyList<Device> devices, RunLog scanLog, CancellationToken ct)
    {
        if (IsRunning)
        {
            scanLog.Line("Graphics cards left out: a graphics driver is being installed");
            return true;
        }

        var earlier = Checks;
        var check = CheckAsync(devices, scanLog: scanLog);

        // WHY this check's own source and not the field later: a newer check from this tab must not be cancelled by it.
        var own = _checkCancel;
        bool complete;
        using (ct.Register(() => DispatcherQueue.TryEnqueue(() =>
        {
            if (own is not null && _checkCancel == own)
            {
                own.Cancel();
            }
        })))
        {
            complete = await check;
        }

        if (Checks is not null && ReferenceEquals(Checks, earlier) && !ct.IsCancellationRequested && _checkCancel is null && !IsRunning)
        {
            // WHY forgotten: this check was cancelled on this tab or failed, and the new scan's results must not show the
            // card as an earlier scan saw it. A cancelled scan goes back to its earlier results, so there they stay.
            Forget();
        }

        return complete;
    }

    /// <summary>NVIDIA or AMD answered the last check, so there is internet. WHY not Intel: its answer can come from the cache.</summary>
    internal bool HeardFromMaker => Checks?.Any(c => c.Offer is not null && c.Gpu.Vendor is GpuVendor.Nvidia or GpuVendor.Amd) == true;

    /// <summary>After a scan without internet. Not while a driver is being installed: that run still needs its card.</summary>
    internal void ForgetFailedCheck()
    {
        if (!IsRunning)
        {
            Forget();
        }
    }

    /// <summary>The cards have to be checked again before anything is said about them.</summary>
    private void Forget()
    {
        Checks = null;
        _statesRead = null;
        ShowRows();
        if (ResultsPanel.Visibility == Visibility.Visible)
        {
            Show(StartPanel);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The History tab put a previous driver back: what is known about that card is out of date.</summary>
    internal void OnRolledBack(HistoryEntry entry)
    {
        if (Checks?.Any(c => string.Equals(c.Gpu.Device.InstanceId, entry.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)) == true)
        {
            Forget();
        }
    }

    /// <summary>A check of the graphics cards is running.</summary>
    internal bool IsChecking => _checkCancel is not null;

    /// <summary>
    /// "Show updates" on a graphics card notification: checks the cards again (the tab's own check). The install still
    /// needs the card's Install button and the confirmation.
    /// </summary>
    internal void CheckFromNotification() => _ = CheckAsync(null);

    private void OnCheckClick(object sender, RoutedEventArgs e) => _ = CheckAsync(null);

    private void OnCancelCheckClick(object sender, RoutedEventArgs e)
    {
        CancelCheckButton.IsEnabled = false;
        _checkCancel?.Cancel();
    }

    /// <param name="devices">Devices of a scan that just ran; null scans again.</param>
    /// <param name="inCards">After a changed channel: its cards say that they are being checked, the page stays.</param>
    /// <param name="scanLog">The log of the scan this check is a step of; null for a check with a log of its own.</param>
    /// <returns>Every card was checked. A card too old for its maker's drivers counts as checked.</returns>
    private async Task<bool> CheckAsync(IReadOnlyList<Device>? devices, bool inCards = false, RunLog? scanLog = null)
    {
        if (IsRunning)
        {
            // The run view stays until the run ends; its "Check again" checks afterwards.
            return false;
        }

        // WHY cancel the previous one: a newer check (another click, a new scan) replaces its result.
        _checkCancel?.Cancel();
        using var cancel = new CancellationTokenSource();
        _checkCancel = cancel;
        ErrorBar.IsOpen = false;
        if (inCards)
        {
            ShowRows(checking: true);
        }
        else
        {
            CancelCheckButton.IsEnabled = true;
            ShowCheckLog(open: false);
            Show(CheckingPanel);
            ScreenFocus.Move(this, CancelCheckButton);
        }

        var channels = new GpuChannels(AppConfig.Settings.NvidiaChannel, AppConfig.Settings.AmdChannel);
        var runLog = scanLog ?? new RunLog(LogKind.GraphicsCheck, DateTimeOffset.UtcNow);
        CheckLog.Attach(runLog);
        runLog.Line($"Channels: NVIDIA {channels.Nvidia}, AMD {channels.Amd}");
        try
        {
            // WHY Task.Run: the scan and the vendor lookups block; the window must stay responsive.
            var (checks, laptop, restartFirst) = await Task.Run(
                async () =>
                {
                    // WHY the history: a release an earlier attempt showed is no update for a card isn't offered
                    // again. Without it (unreadable) the check still works, it just can't know that.
                    var history = EngineCalls.Current.OpenHistory(out _)?.Current;
                    var found = await EngineCalls.Current.CheckGraphics(devices, channels, history, runLog.Line, cancel.Token).ConfigureAwait(false);
                    return (found.Checks, found.Laptop, RestartFirst(history));
                },
                cancel.Token);
            LogChecks(runLog, checks, save: scanLog is null);
            if (_checkCancel == cancel && !IsRunning)
            {
                _restartFirst = restartFirst;

                // WHY the focus stays after a changed channel: it is on the list the user picked from.
                ShowChecks(checks, laptop, moveFocus: !inCards);
            }

            return checks.All(c => c.Error is null || c.Channel is null);
        }
        catch (OperationCanceledException)
        {
            if (scanLog is null)
            {
                runLog.Line("Check cancelled");
                AppLogs.Save(runLog, LogResult.Cancelled, "cancelled");
            }
            else
            {
                scanLog.Line("Graphics card check stopped");
            }

            if (_checkCancel == cancel)
            {
                ShowRows();
                Show(_rows.Count == 0 ? StartPanel : ResultsPanel);
            }

            return false;
        }
        catch (Exception ex)
        {
            // WHY every exception: this runs from click handlers and from the Drivers tab without an await; anything
            // escaping would end the app. The lookups report their own failures per card.
            if (scanLog is null)
            {
                AppLogs.SaveFailure(runLog, ex.Message);
            }
            else
            {
                scanLog.Line($"Graphics card check failed: {ex.Message}");
            }

            if (_checkCancel == cancel)
            {
                ShowError(Fault.Of("Fault_CheckStopped", ex));
                ShowRows();
                Show(_rows.Count == 0 ? StartPanel : ResultsPanel);
            }

            return false;
        }
        finally
        {
            if (_checkCancel == cancel)
            {
                _checkCancel = null;
            }
        }
    }

    /// <summary>Adds each card's result to the log and saves it when it is this check's own.</summary>
    private static void LogChecks(RunLog log, IReadOnlyList<GpuCheck> checks, bool save)
    {
        foreach (var check in checks)
        {
            foreach (string line in LogLines.Gpu(check))
            {
                log.Line(line);
            }
        }

        int updates = checks.Count(c => c.HasUpdate);
        string summary = checks.Count == 0
            ? "no graphics card from NVIDIA, AMD or Intel found"
            : $"graphics cards: {checks.Count}, with an update: {updates}, {checks.Count(c => c.Error is not null)} failed";
        if (!save)
        {
            log.Line($"Graphics cards done: {summary}");
            return;
        }

        log.Line($"Done: {summary}");
        AppLogs.Save(log, checks.Any(c => c.Error is not null) ? LogResult.Failed : LogResult.Succeeded, summary);
    }

    private void ShowChecks(IReadOnlyList<GpuCheck> checks, bool laptop, bool moveFocus = true)
    {
        Checks = checks;
        _laptop = laptop;
        Changed?.Invoke(this, EventArgs.Empty);
        ShowRows();
        if (checks.Count == 0)
        {
            ShowError(new Fault(Strings.Get("Gpu_NoneFound")));
            Show(StartPanel);
            return;
        }

        Show(ResultsPanel);
        if (moveFocus)
        {
            ScreenFocus.Move(this, CheckAgainButton);
        }

        ReadStates();
    }

    /// <summary>Shows <see cref="Checks"/>: in the rows that are there when the cards are the same, else in new ones.</summary>
    /// <param name="checking">A check runs for the cards that have no result for their channel yet.</param>
    private void ShowRows(bool checking = false)
    {
        var checks = Checks ?? [];
        if (!_rows.Select(r => r.Check.Gpu.Device.InstanceId).SequenceEqual(checks.Select(c => c.Gpu.Device.InstanceId), StringComparer.OrdinalIgnoreCase))
        {
            _rows = [.. checks.Select(GpuRow.From)];
            CardsList.ItemsSource = _rows;
        }

        foreach (var (row, check) in _rows.Zip(checks))
        {
            row.Update(check, isChecking: checking && check.NotChecked, _restartFirst.Contains(check.Gpu.Vendor));
        }
    }

    private void OnChannelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: GpuRow row, SelectedIndex: >= 0 and var index } || index >= row.Channels.Count)
        {
            return;
        }

        var channel = row.Channels[index];
        var settings = AppConfig.Settings;
        var next = row.Check.Gpu.Vendor == GpuVendor.Nvidia ? settings with { NvidiaChannel = channel } : settings with { AmdChannel = channel };

        // WHY compare: the list sets the saved choice when it is built, which raises this event too.
        if (next == settings)
        {
            return;
        }

        if (!AppConfig.TrySave(next, out Exception? error))
        {
            ShowError(Fault.Of("Error_SaveSettings", error));

            // WHY back: the results and the Install button are still for the saved channel.
            ((ComboBox)sender).SelectedIndex = row.ChannelIndex;
            return;
        }

        // WHY the old results go now: they are of the other channel, so nobody may install them (the Drivers tab has the card
        // too), also when this check is cancelled or fails.
        Checks = Checks?.Select(c => c.Gpu.Vendor == row.Check.Gpu.Vendor && GpuRow.HasChannelChoice(c)
            ? c with { Channel = channel, Offer = null, State = null, EarlierAttempt = null, Error = null, NotChecked = true }
            : c).ToList();
        _ = CheckAsync(null, inCards: true);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Puts the link at the end of a card's footer under the rest when it doesn't fit next to it.</summary>
    private void OnFooterSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid { Children: [.., FrameworkElement link] })
        {
            bool wide = e.NewSize.Width >= WideFooter;
            Grid.SetRow(link, wide ? 0 : 1);
            Grid.SetColumn(link, wide ? 3 : 0);
            Grid.SetColumnSpan(link, wide ? 1 : 4);
            link.HorizontalAlignment = wide ? HorizontalAlignment.Right : HorizontalAlignment.Left;

            // The link's own padding would indent its text under the line above.
            link.Margin = wide ? default : new Thickness(-8, 0, 0, 0);
        }
    }

    private void OnOpenHistoryClick(object sender, RoutedEventArgs e) => OpenHistoryRequested?.Invoke(this, EventArgs.Empty);

    private void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GpuRow { Check: { HasUpdate: true } check })
        {
            Install(check);
        }
    }

    /// <summary>Asks, then installs the card's driver. Also started from the card's row on the Drivers tab.</summary>
    internal async void Install(GpuCheck check)
    {
        if (IsRunning || Dialogs.AnyOpen)
        {
            return;
        }

        if (_statesRead is { } reading)
        {
            // WHY: the ticks may still change to what Windows has, and the driver goes in with them.
            await reading;
            if (IsRunning || Dialogs.AnyOpen)
            {
                return;
            }
        }

        // WHY read once: what the question shows is what gets installed.
        var chosen = AppConfig.Settings.OptionsFor(check.Gpu.Vendor);
        var card = new CardPlan(check, chosen);
        if (await ConfirmAsync(check, chosen) is not { } atTheEnd)
        {
            return;
        }

        if (TakeRun() is not var (runLock, history))
        {
            return;
        }

        using var _ = runLock;
        StartRunView(
            Strings.Format("Gpu_RunTitle", check.Offer!.Name),
            "",
            [UpdateItem.From(check)]);
        var runLog = new RunLog(LogKind.GraphicsUpdate, DateTimeOffset.UtcNow);
        RunLogView.Attach(runLog);
        runLog.Line($"Planned: {LogLines.Planned(card)}");
        if (await RunAsync(runLog, "Gpu_RunFailed", card, (options, progress, ct) => EngineCalls.Current.UpdateGraphics(card, history, options, progress, ct)) is not { } outcome)
        {
            return;
        }

        _restartFirst = RestartFirst(history.Current);
        await UpdateChecksAsync([check], outcome, history.Current);
        ShowSummary(check, outcome);
        if (RunDialogs.IsDue(atTheEnd, outcome))
        {
            // WHY released here: a restart is refused while a run holds the lock, and this run has ended.
            runLock.Dispose();
            await RunDialogs.CountdownAsync(this, atTheEnd, ShowError);
        }
    }

    /// <summary>Done when the ticks of the options are what Windows has; until then they may still change.</summary>
    internal Task OptionsRead => _statesRead ?? Task.CompletedTask;

    /// <summary>The line about the other cards that get the driver too; empty when there are none.</summary>
    /// <param name="all">The cards of the PC.</param>
    /// <param name="chosen">The cards of the run.</param>
    private static string AlsoUpdated(GpuCheck check, IReadOnlyList<GpuCheck> all, IReadOnlyCollection<GpuCheck> chosen) =>
        GpuChecker.AlsoUpdated(check, all, chosen) is { Count: > 0 } others
            ? Strings.Format(check.Gpu.Vendor == GpuVendor.Amd ? "Confirm_AlsoUpdatesAmd" : "Confirm_AlsoUpdates", string.Join(", ", others.Select(g => GpuUpdateRule.HasNoVendorDriver(g.Device) ? GpuRow.CardName(g) : g.Device.DisplayName)))
            : "";

    /// <summary>What the question before an install says about a card besides its version: what goes in, and its options.</summary>
    /// <param name="chosen">The cards of the run.</param>
    /// <param name="all">The cards of the PC when they were not checked on this tab (an offline folder); null for this tab's.</param>
    internal string AboutInstall(CardPlan card, IReadOnlyCollection<GpuCheck> chosen, IReadOnlyList<GpuCheck>? all = null)
    {
        var vendor = card.Check.Gpu.Vendor;
        var lines = new List<string>();
        if (vendor is GpuVendor.Nvidia or GpuVendor.Amd)
        {
            lines.Add(card.Options.Contains(GpuOption.AmdSoftware) ? Strings.Get("Confirm_CardWhatApp") : Strings.Format("Confirm_CardWhat", GpuRow.VendorName(vendor)));
        }

        if (AlsoUpdated(card.Check, all ?? Checks ?? [], chosen) is { Length: > 0 } others)
        {
            lines.Add(others);
        }

        if (card.Options.Count > 0)
        {
            lines.Add(Strings.Get("Gpu_ConfirmOptions") + " " + string.Join(", ", card.Options.Select(o => Strings.Get($"Option_{o}"))));
        }

        // WHY only for NVIDIA/AMD: their packages are the ones a laptop maker's own driver can rank above.
        if ((all is null ? _laptop : PowerInfo.IsLaptop()) && vendor is GpuVendor.Nvidia or GpuVendor.Amd)
        {
            lines.Add(Strings.Get("Gpu_ConfirmLaptop"));
        }

        return string.Join('\n', lines);
    }

    /// <summary>The Drivers tab installed cards in its own run: shows them as they are now.</summary>
    /// <param name="cards">The cards as this tab checked them; none after a run from a folder: what was offered here is then compared again.</param>
    internal async Task TakeOverAsync(IReadOnlyList<CardPlan> cards, UpdateOutcome outcome, InstallHistory history)
    {
        // WHY: a check of this tab that still runs saw the cards before the run, and would show them that way again.
        _checkCancel?.Cancel();
        _restartFirst = RestartFirst(history);
        await UpdateChecksAsync([.. cards.Select(c => c.Check)], outcome, history);
        ReadStates();
    }

    /// <summary>Takes the run lock and opens the history for a run. Null when one of them is refused; the page says why.</summary>
    private (IDisposable Lock, HistoryFile History)? TakeRun()
    {
        ErrorBar.IsOpen = false;
        IDisposable? runLock;
        try
        {
            runLock = EngineCalls.Current.TakeRunLock();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // WHY catch: the work folder is refused when it can't be trusted, and an exception here would end the app.
            ShowError(Fault.Of("Fault_NothingInstalled", ex));
            return null;
        }

        if (runLock is null)
        {
            ShowError(new Fault(Strings.Get("Error_LockHeld")));
            return null;
        }

        if (EngineCalls.Current.OpenHistory(out Exception? historyError) is not { } history)
        {
            runLock.Dispose();
            ShowError(Fault.Of("Error_History", historyError));
            return null;
        }

        // WHY: a check that still runs would replace the run view when it ends; the run checks the card again itself. WHY
        // only here: refused above, the page must still show that check's result.
        _checkCancel?.Cancel();
        _checkCancel = null;
        return (runLock, history);
    }

    /// <summary>Runs an install or a change of options in the run view and saves its log. Null when it broke off; the view says so.</summary>
    /// <param name="failedTitle">The view's title then.</param>
    /// <param name="card">The card that is installed; null for a change of options.</param>
    private async Task<UpdateOutcome?> RunAsync(
        RunLog runLog,
        string failedTitle,
        CardPlan? card,
        Func<UpdateOptions, IProgress<UpdateEvent>, CancellationToken, Task<UpdateOutcome>> run)
    {
        using var cancel = new CancellationTokenSource();
        _runCancel = cancel;
        var numbers = new RunProgress([], card is null ? [] : [card]);
        _run = numbers;

        // WHY not for options: they take seconds, and a download they need has a bar in its own row.
        RunNumbersBar.Visibility = card is null ? Visibility.Collapsed : Visibility.Visible;
        ShowRun();
        _runTimer.Start();
        UpdateOutcome outcome;
        IsRunning = true;
        Activity.Updating = true;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            var options = new UpdateOptions(AskWhenRestoreOff: (byPolicy, ct) => RunDialogs.AskRestoreOffAsync(this, text => RestorePointText.Text = text, byPolicy, ct));
            var progress = new Progress<UpdateEvent>(e =>
            {
                if (LogLines.Event(e) is { } line)
                {
                    runLog.Line(line);
                }

                numbers.Add(e);
                OnUpdateEvent(e);

                // WHY not for bytes: they come many times a second, and the timer shows them.
                if (e is not DownloadProgressed)
                {
                    ShowRun();
                }
            });
            outcome = await Task.Run(() => run(options, progress, cancel.Token), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // WHY every exception: this is an async void handler, so anything escaping it ends the app mid-run.
            AppLogs.SaveFailure(runLog, ex.Message, numbers);
            IsRunning = false;
            Changed?.Invoke(this, EventArgs.Empty);
            ShowError(Fault.Of("Fault_InstallStopped", ex));
            foreach (var item in _runItems)
            {
                item.Stop();
            }

            RunTitle.Text = Strings.Get(failedTitle);
            RunStatus.Text = "";
            if (!_restorePointSettled)
            {
                RestorePointText.Text = Strings.Get("RestorePoint_None");
            }

            ShowSummaryButtons(rebootRequired: false, ended: false);
            return null;
        }
        finally
        {
            _run = null;
            _runTimer.Stop();
            _runCancel = null;
            IsRunning = false;
            Activity.Updating = false;
        }

        AppLogs.Save(runLog, outcome, numbers);

        // Before the Drivers tab shows the card again.
        Activity.RestartDue |= outcome.RebootRequired;
        return outcome;
    }

    /// <summary>The confirm dialog. Null when the user cancelled, otherwise what to do after the run.</summary>
    private async Task<AfterRun?> ConfirmAsync(GpuCheck check, IReadOnlyList<GpuOption> chosen)
    {
        var offer = check.Offer!;
        var content = new StackPanel { Spacing = 12, MaxWidth = 520 };
        content.Children.Add(Dialogs.Text(Strings.Format(
            "Gpu_ConfirmWhat",
            offer.Name,
            offer.Date.ToString("d", CultureInfo.CurrentCulture),
            GpuRow.CardName(check.Gpu),
            GpuRow.VersionOf(check),
            GpuRow.Size(offer.SizeBytes),
            offer.DownloadFrom)));
        content.Children.Add(Dialogs.Text(
            offer.Vendor == GpuVendor.Intel ? Strings.Get("Gpu_ConfirmBodyIntel")
            : chosen.Contains(GpuOption.AmdSoftware) ? Strings.Get("Gpu_ConfirmBodyApp")
            : Strings.Format("Gpu_ConfirmBody", GpuRow.VendorName(offer.Vendor))));
        if (AlsoUpdated(check, Checks ?? [], [check]) is { Length: > 0 } others)
        {
            content.Children.Add(Dialogs.Text(others));
        }

        if (chosen.Count > 0)
        {
            content.Children.Add(Dialogs.Text(Strings.Get("Gpu_ConfirmOptions") + string.Concat(chosen.Select(o => "\n- " + Strings.Get($"Option_{o}")))));
        }

        // WHY only for NVIDIA/AMD: their packages are the ones a laptop maker's own driver can rank above.
        if (_laptop && offer.Vendor is GpuVendor.Nvidia or GpuVendor.Amd)
        {
            content.Children.Add(Dialogs.Text(Strings.Get("Gpu_ConfirmLaptop")));
        }

        var (choice, after) = RunDialogs.AfterRunChoice();
        content.Children.Add(choice);

        var dialog = Dialogs.Create(XamlRoot, Strings.Get("Gpu_ConfirmTitle"), content, primary: Strings.Get("Confirm_Install"), secondary: null, close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        Dialogs.AddBattery(dialog);
        return await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary ? after() : null;
    }

    private void StartRunView(string title, string status, IReadOnlyList<UpdateItem> items)
    {
        _waitingOptions.Clear();
        _runItems.Clear();
        foreach (var item in items)
        {
            _runItems.Add(item);
        }

        RunTitle.Text = title;
        RunStatus.Text = status;
        RestorePointText.Text = "";
        RunNotes.Text = "";
        RunNotes.Visibility = Visibility.Collapsed;
        _restorePointSettled = false;
        StopButton.Visibility = Visibility.Visible;
        StopButton.IsEnabled = true;
        RestartButton.Visibility = Visibility.Collapsed;
        DoneButton.Visibility = Visibility.Collapsed;
        RecheckButton.Visibility = Visibility.Collapsed;
        ShowRunLog(open: false);
        Show(RunPanel);
        ScreenFocus.Move(this, StopButton);
    }

    /// <summary>The run's numbers: the bar, what it is doing, and the time in the card's row while it is installed.</summary>
    private void ShowRun()
    {
        if (_run?.Read() is not { } now)
        {
            return;
        }

        RunNumbersBar.Show(now);
        if (now.Installing.Count > 0)
        {
            _runItems[0].Installing(now.InstallTime, card: true);
        }

        // WHY not for a change of options: it has rows for what it does, and one sentence of its own. WHY the check of
        // the button: after "Stop", and while the maker's setup runs, the line says why it can't be stopped.
        if (now.Phase == RunPhase.Ending || (StopButton.IsEnabled && _waitingOptions.Count == 0))
        {
            RunStatus.Text = RunText.Status(now, row => _runItems[row].Name);
        }
    }

    /// <summary>Shows all cards as they are after a run, without asking their makers again.</summary>
    /// <param name="installed">The checks the run went by.</param>
    private async Task UpdateChecksAsync(IReadOnlyList<GpuCheck> installed, UpdateOutcome outcome, InstallHistory history)
    {
        History = history;
        IReadOnlyList<Device>? now = null;
        try
        {
            now = await Task.Run(EngineCalls.Current.Scan);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The devices can't be read now; the entries alone say what was installed.
        }

        if (Checks is { } checks)
        {
            Checks = GpuChecker.AfterRun(checks, installed, outcome.Entries, now, history);
        }

        ShowRows();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>"Done": the cards again, with what the run changed.</summary>
    private void OnDoneClick(object sender, RoutedEventArgs e) => BackToCards();

    private void BackToCards()
    {
        if (Checks is not { } checks)
        {
            // A rollback on the History tab has made the results out of date.
            Show(StartPanel);
            return;
        }

        ShowChecks(checks, _laptop);
        if (checks.Any(c => c.NotChecked))
        {
            // The install cancelled the check of another card's changed channel.
            _ = CheckAsync(null, inCards: true);
        }
    }

    private void OnUpdateEvent(UpdateEvent e)
    {
        var card = _runItems[0];
        switch (e)
        {
            case DownloadStarted:
                card.Busy("Downloading");
                break;
            case DownloadProgressed p:
                card.Downloading(p.Progress);
                break;
            case CatalogBusyWait q:
                // WHY no bar: nothing happens to it until then.
                card.Wait("Catalog", RunText.CatalogUntil(q.Wait));
                break;
            case DownloadFinished:
                card.Wait("Downloaded");
                break;
            case PackageVerified:
                card.Wait("Ready");
                break;
            case NotGoingIn when _waitingOptions.Count > 0:
                card.NotChanged();
                break;
            case NotGoingIn:
                card.Skip();
                break;
            case VerifyStarted:
                card.Busy("Checking", "Signature");
                break;
            case GpuPackageExtracting:
                card.Busy("Unpacking");
                break;
            case GpuPartSkipped s:
                RunNotes.Text = (RunNotes.Text.Length > 0 ? RunNotes.Text + "\n" : "") + Strings.Format("Gpu_PartSkipped", s.Device.DisplayName, s.Reason);
                RunNotes.Visibility = Visibility.Visible;
                break;
            case GpuInstallStarted:
                // WHY no Stop from here: the vendor's setup or the PnP install can't be stopped halfway safely.
                StopButton.IsEnabled = false;
                RunStatus.Text = Strings.Get("Gpu_Installing");
                break;
            case GpuOptionsStarted:
                StopButton.IsEnabled = false;
                RunStatus.Text = Strings.Get("Options_Running");
                break;
            case GpuAppInstallStarted:
                // WHY both: after a driver install it has no row that waits for it.
                RunStatus.Text = Strings.Get("Update_AmdSoftware");
                _waitingOptions.GetValueOrDefault(GpuOption.AmdSoftware)?.Busy("Installing");
                break;
            case GpuOptionNote n when _waitingOptions.Remove(n.Option, out var noted):
                noted.Applied();
                break;
            case EntryRecorded { Entry.Option: not null } r:
                ShowOption(r.Entry);
                break;
            case EntryRecorded r:
                if (r.Index == 0)
                {
                    card.Done(r.Entry);
                }
                else
                {
                    // The card's HDMI audio device (AMD) and the PC's other cards that got the driver too get their own entries.
                    var part = UpdateItem.From(r.Entry);
                    part.Done(r.Entry);
                    _runItems.Add(part);
                }

                break;
            case RunEnding:
                // Nothing goes in any more, so there is nothing left to stop.
                StopButton.IsEnabled = false;
                break;
            case RestorePointNotClosed:
                ShowWarning(Strings.Get("Warning_RestorePointNotClosed"));
                break;
            case WorkFolderNotDeleted w:
                ShowWarning(Strings.Format("Warning_WorkFolder", w.Path, w.Error));
                break;
            default:
                if (RunText.RestorePoint(e, out bool settled) is { } text)
                {
                    RestorePointText.Text = text;
                    _restorePointSettled |= settled;
                }

                break;
        }
    }

    private void ShowSummary(GpuCheck check, UpdateOutcome outcome)
    {
        bool installed = outcome.Entries[0].Result is InstallResult.Installed or InstallResult.RebootRequired;
        RunTitle.Text = Strings.Get(installed ? "Gpu_Installed" : "Summary_Nothing");
        string next = RunText.NextStep(outcome);
        RunStatus.Text = !installed ? next
            : Strings.Format("Gpu_HasNow", check.Offer!.Version) + (next.Length > 0 ? " " + next : "");

        EndRunView(outcome);
    }

    private void EndRunView(UpdateOutcome outcome)
    {
        if (!_restorePointSettled)
        {
            // The run ended before a restore point was made (cancelled, refused package, System Restore unavailable).
            RestorePointText.Text = Strings.Get("RestorePoint_None");
        }

        // WHY: the list now says how each part ended, and it stands where the log does.
        ShowRunLog(open: false);
        ShowSummaryButtons(outcome.RebootRequired, ended: true);
    }

    /// <param name="ended">False when the run broke off with an error: what it changed is not known, so only a new check helps.</param>
    private void ShowSummaryButtons(bool rebootRequired, bool ended)
    {
        RunNumbersBar.End();
        StopButton.Visibility = Visibility.Collapsed;
        RestartButton.Visibility = rebootRequired ? Visibility.Visible : Visibility.Collapsed;
        DoneButton.Visibility = ended ? Visibility.Visible : Visibility.Collapsed;
        RecheckButton.Visibility = ended ? Visibility.Collapsed : Visibility.Visible;

        // WHY never the restart button: the next Enter or Space would restart Windows.
        ScreenFocus.Move(this, ended ? DoneButton : RecheckButton);
    }

    private void OnStopClick(object sender, RoutedEventArgs e) => StopUpdate();

    /// <summary>Stops the download or the checks; an install that has started finishes first.</summary>
    internal void StopUpdate()
    {
        if (_runCancel is null)
        {
            return;
        }

        StopButton.IsEnabled = false;
        RunStatus.Text = Strings.Get("Update_Stopping");
        _runCancel.Cancel();
    }

    private void OnReleaseNotesClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GpuRow { ReleaseNotes: { } notes })
        {
            OpenPage(notes);
        }
    }

    private async void OnWindowsUpdateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not HyperlinkButton { DataContext: GpuRow row } link)
        {
            return;
        }

        link.IsEnabled = false;
        if (await WindowsUpdateList.ToggleAsync(row.Check.Gpu.Device.InstanceId) is { } problem)
        {
            ShowError(problem);
        }

        link.IsEnabled = true;
    }

    private void OnIntelPageClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GpuRow { IntelPage: { } page })
        {
            OpenPage(page);
        }
    }

    private void OnDduClick(object sender, RoutedEventArgs e) => OpenPage(new Uri(DduUrl.Text));

    private async void OpenPage(Uri page)
    {
        if (await WebLinks.OpenAsync(page) is { } problem)
        {
            ShowError(new Fault(problem));
        }
    }

    private void OnRestartClick(object sender, RoutedEventArgs e) => RunDialogs.Restart(this, ShowError);

    private void ShowError(Fault fault) => fault.ShowIn(ErrorBar, ErrorDetails);

    private void ShowWarning(string message)
    {
        WarningBar.Message = message;
        WarningBar.IsOpen = true;
    }

    private void OnCheckLogClick(object sender, RoutedEventArgs e) => ShowCheckLog(!CheckLog.IsOpen);

    private void OnRunLogClick(object sender, RoutedEventArgs e) => ShowRunLog(!RunLogView.IsOpen);

    /// <summary>Opens the check's log below the title and the buttons, or puts those back into the middle of the page.</summary>
    private void ShowCheckLog(bool open)
    {
        CheckTitle.HorizontalAlignment = CheckStatus.HorizontalAlignment = open ? HorizontalAlignment.Left : HorizontalAlignment.Center;

        // WHY across both columns in the middle of the page: the space between them would push the title to the left.
        Grid.SetColumnSpan(CheckTitle, open ? 1 : 2);
        CheckHead.MaxWidth = open ? CheckLog.MaxWidth : CheckWidth;
        Grid.SetRow(CheckHead, open ? 0 : 1);
        Grid.SetRow(CheckButtons, open ? 0 : 2);
        Grid.SetColumn(CheckButtons, open ? 1 : 0);
        Grid.SetColumnSpan(CheckButtons, open ? 1 : 2);
        CheckButtons.HorizontalAlignment = open ? HorizontalAlignment.Right : HorizontalAlignment.Center;
        ShowLog(CheckLog, CheckLogButton, open);
    }

    /// <summary>Opens the run's log in the place of its list, or shows the list again.</summary>
    private void ShowRunLog(bool open)
    {
        RunScroll.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        ShowLog(RunLogView, RunLogButton, open);
    }

    private static void ShowLog(LogView log, Button button, bool open)
    {
        if (open)
        {
            log.Open();
        }
        else
        {
            log.Close();
        }

        button.Content = Strings.Get(open ? "Log_HideLive" : "Log_ShowLive");
    }

    private void Show(FrameworkElement panel)
    {
        foreach (var p in (FrameworkElement[])[StartPanel, CheckingPanel, ResultsPanel, RunPanel])
        {
            p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;
        }

        if (panel != CheckingPanel)
        {
            // WHY: a scan's log goes on growing after it, and nobody can look at it here any more.
            CheckLog.Detach();
        }
    }
}
