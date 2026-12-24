using System.Collections.ObjectModel;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Dydus.App;

/// <summary>The History tab: every driver change, run by run, and "Restore previous driver" for the newest one on each device.</summary>
public sealed partial class HistoryPage : Page
{
    private readonly HashSet<string> _opened = [];
    private InstallHistory _history = InstallHistory.Empty;
    private string? _resultLog;
    private bool _busy;

    /// <summary>Raised after a previous driver was put back.</summary>
    internal event EventHandler<RollbackOutcome>? RolledBack;

    /// <summary>Raised after an advanced option of a graphics card was undone.</summary>
    internal event EventHandler? OptionUndone;

    /// <summary>From a click on "Restore previous driver" until its question is answered.</summary>
    private bool _asking;

    public HistoryPage()
    {
        InitializeComponent();
    }

    /// <summary>Reads the history from disk again. Called each time the tab is shown.</summary>
    internal void Reload()
    {
        if (_busy)
        {
            return;
        }

        // WHY under the run lock: a run saves the history by replacing the file, and that replace fails while the
        // file is open here. Holding the lock for the read keeps an update in the CLI from failing on it.
        using var runLock = TakeLock(out bool lockError);
        if (runLock is null)
        {
            if (!lockError)
            {
                ShowResult(InfoBarSeverity.Informational, Strings.Get("History_RunInProgress"), "");
            }

            return;
        }

        if (EngineCalls.Current.OpenHistory(out string? error) is not { } file)
        {
            ShowList(InstallHistory.Empty);
            ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("History_LoadError", error ?? ""));
            return;
        }

        if (ResultBar.Severity == InfoBarSeverity.Informational)
        {
            // The "a run is in progress" note from an earlier try is out of date now.
            ResultBar.IsOpen = false;
        }

        ShowList(file.Current);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => Reload();

    private void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is HistoryRow row)
        {
            Restore(row.Entry);
        }
    }

    /// <summary>"Restore previous" in the summary of an update run: the same question as on this tab.</summary>
    internal void Restore(string entryId)
    {
        if (_history.Entries.FirstOrDefault(e => e.Id == entryId) is { } entry && Rollback.CanRollBack(_history, entry))
        {
            Restore(entry);
        }
    }

    private void OnShowLogClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: HistoryRow { LogPath: { } path } })
        {
            LogsLink.Show(path);
        }
    }

    private void OnResultLogClick(object sender, RoutedEventArgs e)
    {
        if (_resultLog is { } path)
        {
            LogsLink.Show(path);
        }
    }

    /// <summary>"and 5 more drivers": their rows take its place.</summary>
    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: HistoryMore more }
            || HistoryList.ItemsSource is not ObservableCollection<HistoryItem> items)
        {
            return;
        }

        int at = items.IndexOf(more);
        if (at < 0)
        {
            return;
        }

        _opened.Add(more.RunId);
        items.RemoveAt(at);
        for (int i = 0; i < more.Rows.Count; i++)
        {
            items.Insert(at + i, more.Rows[i]);
        }

        // WHY: the clicked button is gone, and the focus would fall back to the top of the window.
        HistoryList.UpdateLayout();
        if (HistoryList.ContainerFromIndex(at) is { } first && FocusManager.FindFirstFocusableElement(first) is Control control)
        {
            control.Focus(FocusState.Programmatic);
        }
    }

    private async void Restore(HistoryEntry entry)
    {
        if (_busy || _asking)
        {
            return;
        }

        if (entry.Option is not null)
        {
            await UndoOptionAsync(entry);
            return;
        }

        IReadOnlyList<IgnoredUpdate>? rules;
        _asking = true;
        try
        {
            rules = await ConfirmAsync(entry);
        }
        finally
        {
            _asking = false;
        }

        if (rules is null)
        {
            return;
        }

        ResultBar.IsOpen = false;
        string name = HistoryRow.NameOf(entry);
        using var runLock = TakeLock(out bool lockError);
        if (runLock is null)
        {
            if (!lockError)
            {
                ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Get("Error_LockHeld"));
            }

            return;
        }

        if (EngineCalls.Current.OpenHistory(out string? historyError) is not { } history)
        {
            ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("History_LoadError", historyError ?? ""));
            return;
        }

        SetBusy(true, Strings.Format("Restore_Checking", name));
        var runLog = new RunLog(LogKind.Rollback, DateTimeOffset.UtcNow);
        runLog.Line($"Roll back {entry.DeviceName} ({entry.DeviceInstanceId}): {entry.New.Version ?? "(new driver)"} -> {entry.Old.Version}, history entry {entry.Id}");
        try
        {
            // The ID, not the row's entry: the file was read again under the lock and is what Prepare checks.
            var (plan, problem) = await Task.Run(() => EngineCalls.Current.PrepareRollback(history.Current, entry.Id));
            if (plan is null)
            {
                string? failed = AppLogs.SaveFailure(runLog, problem?.Message ?? "the entry can't be rolled back");
                ShowResult(InfoBarSeverity.Error, Strings.Get("Restore_NotRestored"), problem?.Message ?? "", log: failed);
                return;
            }

            runLog.Line($"Backed-up driver checked: {plan.InfPath}");
            if (!plan.RevocationChecked)
            {
                runLog.Line("Note: the old driver's signature is valid, but whether its certificate was revoked could not be checked (no connection to the certificate servers).");
            }

            BusyText.Text = Strings.Format("Restore_Installing", name);
            if (Activity.CloseWhenDone)
            {
                ShowClosingNote();
            }
            var outcome = await Task.Run(() => EngineCalls.Current.RollBack(plan, history));
            runLog.Line(LogLines.Entry(outcome.Entry) + (outcome.RebootRequired ? ", restart needed" : ""));
            foreach (var other in outcome.Others)
            {
                runLog.Line($"Windows took along: {LogLines.Entry(other)}");
            }

            if (outcome.WindowsLog is { } said)
            {
                runLog.Line(LogLines.WindowsSaid(said));
            }

            string? log = AppLogs.Save(runLog, outcome.Succeeded ? LogResult.Succeeded : LogResult.Failed, LogLines.Entry(outcome.Entry));
            string? ignoring = outcome.Succeeded && rules.Count > 0 ? StopOffering(rules) : null;
            ShowOutcome(outcome, name, plan.RevocationChecked, ignoring, log);
            if (outcome.Succeeded)
            {
                RolledBack?.Invoke(this, outcome);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or InfFormatException or System.ComponentModel.Win32Exception)
        {
            string? log = AppLogs.SaveFailure(runLog, ex.Message);
            ShowResult(InfoBarSeverity.Error, Strings.Get("Restore_NotRestored"), ex.Message, log: log);
        }
        finally
        {
            SetBusy(false, "");

            // From memory: the lock is still held here, so Reload would not get it.
            ShowList(history.Current);
        }
    }

    /// <summary>"Undo" on an advanced option of a graphics card: asks, puts back what was there and takes the tick away.</summary>
    private async Task UndoOptionAsync(HistoryEntry entry)
    {
        if (GpuOptionRun.OptionOf(entry) is not { } option)
        {
            return;
        }

        string name = Strings.Get($"Option_{option}");
        var dialog = Dialogs.Create(
            XamlRoot,
            Strings.Get("Undo_Title"),
            Dialogs.Text(Strings.Format(option == GpuOption.AmdSoftware ? "Undo_BodyApp" : AmdPart.Of(option) is null ? "Undo_Body" : "Undo_BodyPart", name)),
            primary: Strings.Get("History_Undo"),
            secondary: null,
            close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        _asking = true;
        try
        {
            if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
            {
                return;
            }
        }
        finally
        {
            _asking = false;
        }

        ResultBar.IsOpen = false;
        using var runLock = TakeLock(out bool lockError);
        if (runLock is null)
        {
            if (!lockError)
            {
                ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Get("Error_LockHeld"));
            }

            return;
        }

        if (EngineCalls.Current.OpenHistory(out string? historyError) is not { } history)
        {
            ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("History_LoadError", historyError ?? ""));
            return;
        }

        SetBusy(true, Strings.Format("Undo_Busy", name));
        var runLog = new RunLog(LogKind.Rollback, DateTimeOffset.UtcNow);
        runLog.Line($"Undo: {LogLines.Entry(entry)}, history entry {entry.Id}");
        try
        {
            var outcome = await Task.Run(() => EngineCalls.Current.UndoOption(history, entry));
            runLog.Line(LogLines.Entry(outcome.Entry));
            string? log = AppLogs.Save(runLog, outcome.Succeeded ? LogResult.Succeeded : LogResult.Failed, LogLines.Entry(outcome.Entry));
            if (!outcome.Succeeded)
            {
                ShowResult(InfoBarSeverity.Error, Strings.Get("Option_NotUndone"), outcome.Entry.Message ?? "", log: log);
                return;
            }

            Activity.RestartDue |= outcome.RebootRequired;

            // WHY: the tick would apply it again with the next driver.
            var settings = GpuOptionRun.VendorOf(entry) is { } vendor ? AppConfig.Settings.WithOption(vendor, option, chosen: false) : AppConfig.Settings;
            string body = AppConfig.TrySave(settings, out string? error)
                ? Strings.Format("Undo_DoneBody", name)
                : Strings.Format("Error_SaveSettings", error ?? "");
            OptionUndone?.Invoke(this, EventArgs.Empty);
            ShowResult(
                outcome.RebootRequired || error is not null ? InfoBarSeverity.Warning : InfoBarSeverity.Success,
                Strings.Get(outcome.RebootRequired ? "Restore_Restart" : "Undo_Done"),
                body,
                outcome.RebootRequired,
                log);
        }
        catch (Exception ex)
        {
            // WHY every exception: this runs from a click handler nobody awaits, so anything escaping it ends the app.
            ShowResult(InfoBarSeverity.Error, Strings.Get("Option_NotUndone"), ex.Message, log: AppLogs.SaveFailure(runLog, ex.Message));
        }
        finally
        {
            SetBusy(false, "");
            ShowList(history.Current);
        }
    }

    /// <summary>
    /// The restore question. Null when the user cancelled, otherwise the rules to save once the old driver is back
    /// (none when the user unticked the box, or the entry is a graphics card's).
    /// </summary>
    private async Task<IReadOnlyList<IgnoredUpdate>?> ConfirmAsync(HistoryEntry entry)
    {
        IReadOnlyList<IgnoredUpdate> rules;
        IReadOnlyList<Device> along = [];

        // WHY disabled: the scan may take a second, and the greyed list shows that the click was taken.
        HistoryList.IsEnabled = false;
        try
        {
            var present = await Task.Run(EngineCalls.Current.Scan);
            rules = Rollback.RulesAgainst(entry, present);
            along = Rollback.TakesAlong(entry, present);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The devices can't be read; the restore itself will say so.
            rules = [];
        }
        finally
        {
            HistoryList.IsEnabled = true;
        }

        var content = new StackPanel { Spacing = 12, MaxWidth = 520 };
        content.Children.Add(Dialogs.Text(Strings.Format("Restore_Body", HistoryRow.NameOf(entry), HistoryRow.VersionOf(entry, entry.New) ?? "?", HistoryRow.VersionOf(entry, entry.Old) ?? "?")));
        if (along.Count > 0)
        {
            content.Children.Add(Dialogs.Text(Strings.Format("Restore_Along", string.Join(", ", along.Select(d => d.DisplayName)))));
        }

        if (HistoryRuns.CardVendor(entry) is { } vendor)
        {
            // WHY said before and not after: only here the user can still decide because of it.
            content.Children.Add(Dialogs.Text((vendor == GpuVendor.Nvidia ? Strings.Get("Gpu_RollbackAudio") + " " : "") + Strings.Get("Gpu_RollbackNote")));
        }

        // WHY ticked: whoever goes back has a reason, and the next check would offer and tick the same driver again.
        var dontOffer = new CheckBox { IsChecked = rules.Count > 0 };
        if (rules.Count > 0)
        {
            dontOffer.Content = Strings.Format("Restore_DontOffer", rules[0].Version!);
            content.Children.Add(dontOffer);
        }

        var dialog = Dialogs.Create(
            XamlRoot,
            Strings.Get("Restore_Title"),
            content,
            primary: Strings.Get("Restore_Confirm"),
            secondary: null,
            close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        return await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary ? null
            : dontOffer.IsChecked == true ? rules
            : [];
    }

    /// <summary>Saves the rules; returns what to tell the user.</summary>
    private static string StopOffering(IReadOnlyList<IgnoredUpdate> rules) =>
        AppConfig.TrySave(rules.Aggregate(AppConfig.Settings, (settings, rule) => settings.Ignore(rule)), out string? error)
            ? Strings.Format("Restore_NotOfferedAgain", rules[0].Version!)
            : Strings.Format("Error_SaveSettings", error ?? "");

    /// <param name="name">The device, named as in the question.</param>
    /// <param name="revocationChecked">False adds a note that the old driver's certificate revocation could not be checked.</param>
    /// <param name="ignoring">What happens with the version the device had, or null.</param>
    /// <param name="log">The rollback's log file, or null when it could not be saved.</param>
    private void ShowOutcome(RollbackOutcome outcome, string name, bool revocationChecked, string? ignoring, string? log)
    {
        var entry = outcome.Entry;
        if (!outcome.Succeeded)
        {
            ShowResult(InfoBarSeverity.Error, Strings.Get("Restore_NotRestored"), entry.Message ?? "", outcome.RebootRequired, log);
            return;
        }

        string body = Strings.Format("Restore_DoneBody", name, HistoryRow.VersionOf(entry, entry.New) ?? "?");
        if (!revocationChecked)
        {
            body += " " + Strings.Get("Restore_RevocationNotChecked");
        }

        if (ignoring is not null)
        {
            body += " " + ignoring;
        }

        // WHY the engine's message as is: same as for a failure.
        if (outcome.Warning is { } warning)
        {
            body += " " + warning;
        }

        if (outcome.RebootRequired)
        {
            ShowResult(InfoBarSeverity.Warning, Strings.Get("Restore_Restart"), body, showRestart: true, log);
        }
        else
        {
            ShowResult(outcome.Warning is null ? InfoBarSeverity.Success : InfoBarSeverity.Warning, Strings.Get("Restore_Done"), body, log: log);
        }
    }

    private void OnRestartClick(object sender, RoutedEventArgs e) =>
        RunDialogs.Restart(error => ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), error, showRestart: true));

    /// <summary>The run lock, or null when another run holds it or the work folder can't be trusted (shown in the bar).</summary>
    private IDisposable? TakeLock(out bool error)
    {
        try
        {
            error = false;
            return EngineCalls.Current.TakeRunLock();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // WHY caught here: this runs in UI event handlers, where an exception would end the app.
            error = true;
            ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), ex.Message);
            return null;
        }
    }

    private void ShowList(InstallHistory history)
    {
        _history = history;
        var items = HistoryRow.From(history, _opened);
        HistoryList.ItemsSource = new ObservableCollection<HistoryItem>(items);
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The window was closed during a restore: say it will close when the restore ends.</summary>
    internal void ShowClosingNote()
    {
        if (_busy && !BusyText.Text.EndsWith(Strings.Get("Restore_ClosingNote"), StringComparison.Ordinal))
        {
            BusyText.Text += " " + Strings.Get("Restore_ClosingNote");
        }
    }

    private void SetBusy(bool busy, string text)
    {
        _busy = busy;
        Activity.Restoring = busy;
        BusyText.Text = text;
        BusyPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        // WHY disable the list: one rollback at a time, and the rows are rebuilt when it ends.
        HistoryList.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
    }

    private void ShowResult(InfoBarSeverity severity, string title, string message, bool showRestart = false, string? log = null)
    {
        _resultLog = log;
        LogLink.Visibility = log is null ? Visibility.Collapsed : Visibility.Visible;
        ResultBar.Severity = severity;
        ResultBar.Title = title;
        ResultBar.Message = message;
        RestartButton.Visibility = showRestart ? Visibility.Visible : Visibility.Collapsed;
        ResultBar.IsOpen = true;
    }
}
