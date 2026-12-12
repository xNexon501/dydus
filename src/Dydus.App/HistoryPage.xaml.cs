using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The History tab: every driver change, and "Restore previous driver" for the newest one on each device.</summary>
public sealed partial class HistoryPage : Page
{
    private bool _busy;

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

    private async void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        if (_busy || (sender as FrameworkElement)?.DataContext is not HistoryRow row)
        {
            return;
        }

        var entry = row.Entry;
        var rule = await RuleAgainstAsync(entry);
        var content = new StackPanel { Spacing = 12, MaxWidth = 520 };
        content.Children.Add(Dialogs.Text(Strings.Format("Restore_Body", entry.DeviceName, entry.New.Version ?? "?", entry.Old.Version ?? "?")));

        // WHY ticked: whoever goes back has a reason, and the next check would offer and tick the same driver again.
        var dontOffer = new CheckBox { IsChecked = rule is not null };
        if (rule is not null)
        {
            dontOffer.Content = Strings.Format("Restore_DontOffer", rule.Version!);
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
        if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return;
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

        SetBusy(true, Strings.Format("Restore_Checking", entry.DeviceName));
        var runLog = new RunLog(LogKind.Rollback, DateTimeOffset.UtcNow);
        RunLogView.Attach(runLog);
        RunLogView.Visibility = Visibility.Visible;
        runLog.Line($"Roll back {entry.DeviceName} ({entry.DeviceInstanceId}): {entry.New.Version ?? "(new driver)"} -> {entry.Old.Version}, history entry {entry.Id}");
        try
        {
            // The ID, not the row's entry: the file was read again under the lock and is what Prepare checks.
            var (plan, problem) = await Task.Run(() => EngineCalls.Current.PrepareRollback(history.Current, entry.Id));
            if (plan is null)
            {
                AppLogs.SaveFailure(runLog, problem?.Message ?? "the entry can't be rolled back");
                ShowResult(InfoBarSeverity.Error, Strings.Get("Restore_NotRestored"), problem?.Message ?? "");
                return;
            }

            runLog.Line($"Backed-up driver checked: {plan.InfPath}");
            if (!plan.RevocationChecked)
            {
                runLog.Line("Note: the old driver's signature is valid, but whether its certificate was revoked could not be checked (no connection to the certificate servers).");
            }

            BusyText.Text = Strings.Format("Restore_Installing", entry.DeviceName);
            if (Activity.CloseWhenDone)
            {
                ShowClosingNote();
            }
            var outcome = await Task.Run(() => EngineCalls.Current.RollBack(plan, history));
            runLog.Line(LogLines.Entry(outcome.Entry) + (outcome.RebootRequired ? ", restart needed" : ""));
            AppLogs.Save(runLog, outcome.Succeeded ? LogResult.Succeeded : LogResult.Failed, LogLines.Entry(outcome.Entry));
            string? ignoring = outcome.Succeeded && rule is not null && dontOffer.IsChecked == true ? StopOffering(rule) : null;
            ShowOutcome(outcome, plan.RevocationChecked, ignoring);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or InfFormatException or System.ComponentModel.Win32Exception)
        {
            AppLogs.SaveFailure(runLog, ex.Message);
            ShowResult(InfoBarSeverity.Error, Strings.Get("Restore_NotRestored"), ex.Message);
        }
        finally
        {
            SetBusy(false, "");

            // From memory: the lock is still held here, so Reload would not get it.
            ShowList(history.Current);
        }
    }

    /// <summary>The rule "don't offer this version again" for the dialog, or null when it makes no sense for the entry.</summary>
    private static async Task<IgnoredUpdate?> RuleAgainstAsync(HistoryEntry entry)
    {
        try
        {
            return await Task.Run(() => Rollback.RuleAgainst(entry, EngineCalls.Current.Scan()));
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The devices can't be read; the restore itself will say so.
            return null;
        }
    }

    /// <summary>Saves the rule; returns what to tell the user.</summary>
    private static string StopOffering(IgnoredUpdate rule) =>
        AppConfig.TrySave(AppConfig.Settings.Ignore(rule), out string? error)
            ? Strings.Format("Restore_NotOfferedAgain", rule.Version!)
            : Strings.Format("Error_SaveSettings", error ?? "");

    /// <param name="revocationChecked">False adds a note that the old driver's certificate revocation could not be checked.</param>
    /// <param name="ignoring">What happens with the version the device had, or null.</param>
    private void ShowOutcome(RollbackOutcome outcome, bool revocationChecked, string? ignoring)
    {
        var entry = outcome.Entry;
        if (!outcome.Succeeded)
        {
            ShowResult(InfoBarSeverity.Error, Strings.Get("Restore_NotRestored"), entry.Message ?? "", outcome.RebootRequired);
            return;
        }

        string body = Strings.Format("Restore_DoneBody", entry.DeviceName, entry.New.Version ?? "?");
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
            ShowResult(InfoBarSeverity.Warning, Strings.Get("Restore_Restart"), body, showRestart: true);
        }
        else
        {
            ShowResult(outcome.Warning is null ? InfoBarSeverity.Success : InfoBarSeverity.Warning, Strings.Get("Restore_Done"), body);
        }
    }

    private void OnRestartClick(object sender, RoutedEventArgs e)
    {
        if (EngineCalls.Current.Restart() is { } error)
        {
            ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Error_Restart", error));
        }
    }

    /// <summary>The run lock, or null when another run holds it or the work folder can't be trusted (shown in the bar).</summary>
    private FileStream? TakeLock(out bool error)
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
        var rows = HistoryRow.From(history);
        HistoryList.ItemsSource = rows;
        EmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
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

    private void ShowResult(InfoBarSeverity severity, string title, string message, bool showRestart = false)
    {
        ResultBar.Severity = severity;
        ResultBar.Title = title;
        ResultBar.Message = message;
        RestartButton.Visibility = showRestart ? Visibility.Visible : Visibility.Collapsed;
        ResultBar.IsOpen = true;
    }
}
