using System.Collections.ObjectModel;
using System.Globalization;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// The Graphics card tab: each GPU, what its vendor offers on the chosen channel, and the install of that package
/// (one card per run, display and HDMI audio driver only).
/// </summary>
public sealed partial class GpuPage : Page
{
    private readonly ObservableCollection<UpdateItem> _runItems = [];
    private CancellationTokenSource? _checkCancel;
    private CancellationTokenSource? _runCancel;
    private bool _restorePointSettled;

    public GpuPage()
    {
        InitializeComponent();
        RunList.ItemsSource = _runItems;
    }

    /// <summary>An install from this tab is running.</summary>
    internal bool IsRunning { get; private set; }

    /// <summary>
    /// After "Scan my PC" on the Drivers tab: checks the graphics cards among the scanned devices, so the result
    /// waits here. Skipped while an install from this tab runs (its view stays until the user moves on).
    /// </summary>
    internal void CheckFromScan(IReadOnlyList<Device> devices)
    {
        if (!IsRunning)
        {
            _ = CheckAsync(devices);
        }
    }

    /// <summary>A check of the graphics cards is running.</summary>
    internal bool IsChecking => _checkCancel is not null;

    /// <summary>
    /// "Install now" on a graphics card notification: checks the cards again (the tab's own check). The install still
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
    private async Task CheckAsync(IReadOnlyList<Device>? devices)
    {
        if (IsRunning)
        {
            // The run view stays until the run ends; its "Check again" checks afterwards.
            return;
        }

        // WHY cancel the previous one: a newer check (another click, a new scan) replaces its result.
        _checkCancel?.Cancel();
        using var cancel = new CancellationTokenSource();
        _checkCancel = cancel;
        ErrorBar.IsOpen = false;
        CancelCheckButton.IsEnabled = true;
        Show(CheckingPanel);
        var channels = new GpuChannels(AppConfig.Settings.NvidiaChannel, AppConfig.Settings.AmdChannel);
        var runLog = new RunLog(LogKind.GraphicsCheck, DateTimeOffset.UtcNow);
        CheckLog.Attach(runLog);
        runLog.Line($"Channels: NVIDIA {channels.Nvidia}, AMD {channels.Amd}");
        try
        {
            // WHY Task.Run: the scan and the vendor lookups block; the window must stay responsive.
            var (checks, laptop) = await Task.Run(
                async () =>
                {
                    // WHY the history: a release an earlier attempt showed is no update for a card isn't offered
                    // again. Without it (unreadable) the check still works, it just can't know that.
                    var history = EngineCalls.Current.OpenHistory(out _)?.Current;
                    return await EngineCalls.Current.CheckGraphics(devices, channels, history, runLog.Line, cancel.Token).ConfigureAwait(false);
                },
                cancel.Token);
            SaveCheckLog(runLog, checks);
            if (_checkCancel == cancel && !IsRunning)
            {
                ShowChecks(checks, laptop);
            }
        }
        catch (OperationCanceledException)
        {
            runLog.Line("Check cancelled");
            AppLogs.Save(runLog, LogResult.Cancelled, "cancelled");
            if (_checkCancel == cancel)
            {
                Show(CardsList.ItemsSource is null ? StartPanel : ResultsPanel);
            }
        }
        catch (Exception ex)
        {
            // WHY every exception: this runs from click handlers and from the Drivers tab without an await; anything
            // escaping would end the app. The lookups report their own failures per card.
            AppLogs.SaveFailure(runLog, ex.Message);
            if (_checkCancel == cancel)
            {
                ShowError(ex.Message);
                Show(CardsList.ItemsSource is null ? StartPanel : ResultsPanel);
            }
        }
        finally
        {
            if (_checkCancel == cancel)
            {
                _checkCancel = null;
            }
        }
    }

    /// <summary>Ends a check's log with each card's result and saves it.</summary>
    private static void SaveCheckLog(RunLog log, IReadOnlyList<GpuCheck> checks)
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
            : $"graphics cards: {checks.Count}, with an update: {updates}, failed: {checks.Count(c => c.Error is not null)}";
        log.Line($"Done: {summary}");
        AppLogs.Save(log, checks.Any(c => c.Error is not null) ? LogResult.Failed : LogResult.Succeeded, summary);
    }

    private void ShowChecks(IReadOnlyList<GpuCheck> checks, bool laptop)
    {
        if (checks.Count == 0)
        {
            CardsList.ItemsSource = null;
            ShowError(Strings.Get("Gpu_NoneFound"));
            Show(StartPanel);
            return;
        }

        CardsList.ItemsSource = checks.Select(GpuRow.From).ToList();

        // WHY only for NVIDIA/AMD: their packages are the ones a laptop maker's own driver can rank above.
        LaptopBar.IsOpen = laptop && checks.Any(c => c.Gpu.Vendor is GpuVendor.Nvidia or GpuVendor.Amd);
        Show(ResultsPanel);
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

        if (!AppConfig.TrySave(next, out string? error))
        {
            ShowError(Strings.Format("Error_SaveSettings", error ?? ""));

            // WHY back: the results and the Install button are still for the saved channel.
            ((ComboBox)sender).SelectedIndex = row.ChannelIndex;
            return;
        }

        _ = CheckAsync(null);
    }

    private async void OnInstallClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not GpuRow { Check: { HasUpdate: true } check })
        {
            return;
        }

        if (await ConfirmAsync(check) is not { } autoRestart)
        {
            return;
        }

        // WHY: a check started while the dialog was open (e.g. by "Scan my PC") would replace the run view when it
        // ends; the run checks the card again itself.
        _checkCancel?.Cancel();
        _checkCancel = null;

        ErrorBar.IsOpen = false;
        FileStream? runLock;
        try
        {
            runLock = EngineCalls.Current.TakeRunLock();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // WHY catch: the work folder is refused when it can't be trusted, and an exception here would end the app.
            ShowError(ex.Message);
            return;
        }

        using var _ = runLock;
        if (runLock is null)
        {
            ShowError(Strings.Get("Error_LockHeld"));
            return;
        }

        if (EngineCalls.Current.OpenHistory(out string? historyError) is not { } history)
        {
            ShowError(Strings.Format("Error_History", historyError ?? ""));
            return;
        }

        StartRunView(check);
        var runLog = new RunLog(LogKind.GraphicsUpdate, DateTimeOffset.UtcNow);
        RunLogView.Attach(runLog);
        runLog.Line($"Planned: {check.Gpu.Device.DisplayName}: {check.Gpu.Device.Driver?.Version ?? "no driver"} -> {check.Offer!.Name} ({check.Offer.Vendor}, {check.Channel})");
        using var cancel = new CancellationTokenSource();
        _runCancel = cancel;
        UpdateOutcome outcome;
        IsRunning = true;
        Activity.Updating = true;
        try
        {
            var options = new UpdateOptions(AskWhenRestoreOff: (byPolicy, ct) => RunDialogs.AskRestoreOffAsync(this, text => RestorePointText.Text = text, byPolicy, ct));
            var progress = new Progress<UpdateEvent>(e =>
            {
                if (LogLines.Event(e) is { } line)
                {
                    runLog.Line(line);
                }

                OnUpdateEvent(e);
            });
            outcome = await Task.Run(() => EngineCalls.Current.UpdateGraphics(check, history, options, progress, cancel.Token), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // WHY every exception: this is an async void handler, so anything escaping it ends the app mid-run.
            AppLogs.SaveFailure(runLog, ex.Message);
            ShowError(ex.Message);
            _runItems[0].IsBusy = false;
            RunTitle.Text = Strings.Get("Gpu_RunFailed");
            RunStatus.Text = "";
            if (!_restorePointSettled)
            {
                RestorePointText.Text = Strings.Get("RestorePoint_None");
            }

            ShowSummaryButtons(rebootRequired: false);
            return;
        }
        finally
        {
            _runCancel = null;
            IsRunning = false;
            Activity.Updating = false;
        }

        AppLogs.Save(runLog, outcome);
        ShowSummary(outcome);
        if (autoRestart && outcome.RebootRequired && !Activity.CloseWhenDone)
        {
            // WHY released here: the restart is refused while a run holds the lock, and this run has ended.
            runLock.Dispose();
            await RunDialogs.CountdownRestartAsync(this, ShowError);
        }
    }

    /// <summary>The confirm dialog. Null when the user cancelled, otherwise whether to restart automatically.</summary>
    private async Task<bool?> ConfirmAsync(GpuCheck check)
    {
        var offer = check.Offer!;
        var device = check.Gpu.Device;
        var content = new StackPanel { Spacing = 12, MaxWidth = 520 };
        content.Children.Add(Dialogs.Text(Strings.Format(
            "Gpu_ConfirmWhat",
            offer.Name,
            offer.Date.ToString("d", CultureInfo.CurrentCulture),
            device.DisplayName,
            device.Driver?.Version ?? Strings.Get("Row_NoDriver"),
            GpuRow.Size(offer.SizeBytes),
            offer.DownloadFrom)));
        content.Children.Add(Dialogs.Text(offer.Vendor == GpuVendor.Intel ? Strings.Get("Gpu_ConfirmBodyIntel") : Strings.Format("Gpu_ConfirmBody", GpuRow.VendorName(offer.Vendor))));
        var restart = new CheckBox { Content = Strings.Get("Confirm_AutoRestart"), IsChecked = false };
        content.Children.Add(restart);

        var dialog = Dialogs.Create(XamlRoot, Strings.Get("Gpu_ConfirmTitle"), content, primary: Strings.Get("Confirm_Install"), secondary: null, close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        return await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary ? restart.IsChecked == true : null;
    }

    private void StartRunView(GpuCheck check)
    {
        _runItems.Clear();
        _runItems.Add(new UpdateItem
        {
            Name = check.Gpu.Device.DisplayName,
            Versions = check.Offer!.Name,
            Status = Strings.Get("Item_Queued"),
        });
        RunTitle.Text = Strings.Format("Gpu_RunTitle", check.Offer.Name);
        RunStatus.Text = Strings.Get("Update_Starting");
        RestorePointText.Text = "";
        RunNotes.Text = "";
        RunNotes.Visibility = Visibility.Collapsed;
        _restorePointSettled = false;
        StopButton.Visibility = Visibility.Visible;
        StopButton.IsEnabled = true;
        RestartButton.Visibility = Visibility.Collapsed;
        DoneButton.Visibility = Visibility.Collapsed;
        Show(RunPanel);
    }

    private void OnUpdateEvent(UpdateEvent e)
    {
        var card = _runItems[0];
        switch (e)
        {
            case DownloadStarted:
                card.Busy(Strings.Get("Item_Downloading"));
                break;
            case DownloadProgressed p:
                card.Downloading(p.Progress);
                break;
            case CatalogQuotaWait q:
                card.Busy(RunText.CatalogWait(q.Wait));
                break;
            case DownloadFinished:
                card.IsBusy = false;
                card.Status = Strings.Get("Item_Downloaded");
                break;
            case VerifyStarted:
                card.Busy(Strings.Get("Item_Verifying"));
                break;
            case GpuPackageExtracting:
                card.Busy(Strings.Get("Gpu_Extracting"));
                break;
            case GpuPartSkipped s:
                RunNotes.Text = (RunNotes.Text.Length > 0 ? RunNotes.Text + "\n" : "") + Strings.Format("Gpu_PartSkipped", s.Device.DisplayName, s.Reason);
                RunNotes.Visibility = Visibility.Visible;
                break;
            case GpuInstallStarted s:
                // WHY no Stop from here: the vendor's setup or the PnP install can't be stopped halfway safely.
                StopButton.IsEnabled = false;
                card.Busy(Strings.Get("Item_Installing"));
                RunStatus.Text = Strings.Format("Gpu_Installing", s.Device.DisplayName);
                break;
            case EntryRecorded r:
                if (r.Index == 0)
                {
                    card.Done(r.Entry);
                }
                else
                {
                    // The card's HDMI audio device (AMD) gets its own entry.
                    var audio = new UpdateItem
                    {
                        Name = r.Entry.DeviceName,
                        Versions = $"{r.Entry.Old.Version ?? Strings.Get("Row_NoDriver")}  ->  {r.Entry.New.Version ?? "?"}",
                    };
                    audio.Done(r.Entry);
                    _runItems.Add(audio);
                }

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

    private void ShowSummary(UpdateOutcome outcome)
    {
        (RunTitle.Text, RunStatus.Text) = RunText.Summary(outcome);
        if (outcome.Entries.Any(e => e.Result is InstallResult.Installed or InstallResult.RebootRequired))
        {
            // WHY say it: rollback puts the previous drivers back, not the helper components the package brought.
            RunStatus.Text = (RunStatus.Text.Length > 0 ? RunStatus.Text + " " : "") + Strings.Get("Gpu_RollbackNote");
        }

        if (!_restorePointSettled)
        {
            // The run ended before a restore point was made (cancelled, refused package, System Restore unavailable).
            RestorePointText.Text = Strings.Get("RestorePoint_None");
        }

        ShowSummaryButtons(outcome.RebootRequired);
    }

    private void ShowSummaryButtons(bool rebootRequired)
    {
        StopButton.Visibility = Visibility.Collapsed;
        RestartButton.Visibility = rebootRequired ? Visibility.Visible : Visibility.Collapsed;
        DoneButton.Visibility = Visibility.Visible;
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

    private void OnCopyReleaseNotesClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GpuRow { ReleaseNotes: { } notes })
        {
            CopyLink(notes.AbsoluteUri);
        }
    }

    private void OnCopyIntelPageClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GpuRow { IntelPage: { } page })
        {
            CopyLink(page.AbsoluteUri);
        }
    }

    private void OnCopyDduClick(object sender, RoutedEventArgs e) => CopyLink(DduUrl.Text);

    private void CopyLink(string url)
    {
        if (ClipboardText.TryCopy(url) is { } error)
        {
            ShowError(Strings.Format("Gpu_CopyFailed", error));
        }
    }

    private void OnRestartClick(object sender, RoutedEventArgs e) => RunDialogs.Restart(ShowError);

    private void ShowError(string message)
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

    private void Show(FrameworkElement panel)
    {
        foreach (var p in (FrameworkElement[])[StartPanel, CheckingPanel, ResultsPanel, RunPanel])
        {
            p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
