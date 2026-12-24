using System.Globalization;
using System.Text;
using Dydus.Core.DriverPackages;
using Dydus.Core.Logging;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The Tools tab, "Old driver packages".</summary>
public sealed partial class ToolsPage
{
    /// <summary>Every candidate of the last read; rows for devices that are not connected are shown only when asked.</summary>
    private List<CleanupRow> _cleanupRows = [];

    /// <summary>Third-party packages in the store at the last read; 0 before the first read.</summary>
    private int _packageCount;

    /// <summary>The store was read at least once: an empty list then says so instead of showing nothing.</summary>
    private bool _cleanupRead;
    private bool _finding;

    private List<CleanupRow> VisibleCleanupRows =>
        [.. _cleanupRows.Where(r => NotConnectedBox.IsChecked == true || r.Candidate.Reason != CleanupReason.NotConnectedOnly)];

    private void OnFindClick(object sender, RoutedEventArgs e)
    {
        CleanupStatus.CloseResult();
        Find(afterRemoval: false);
    }

    /// <summary>
    /// Reads the driver store and the devices. WHY only on a click: nothing is read about the PC until the user asks.
    /// A local read, never the network.
    /// </summary>
    /// <param name="afterRemoval">A read failure is added to the removal's result instead of replacing it.</param>
    private async void Find(bool afterRemoval)
    {
        if (_busy || _finding)
        {
            return;
        }

        _finding = true;
        FindButton.IsEnabled = false;
        CleanupStatus.ShowBusy(Strings.Get("Cleanup_Finding"));
        UpdateTiles();
        try
        {
            var list = await Task.Run(StoreCleaner.Find);
            ShowCandidates(list, afterRemoval);
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void handler; anything escaping it would end the app.
            string failure = Strings.Format("Cleanup_ReadFailed", ex.Message);
            if (afterRemoval && CleanupStatus.HasResult)
            {
                CleanupStatus.AddToResult(failure);
            }
            else
            {
                ShowCleanupResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), failure);
            }
        }
        finally
        {
            _finding = false;
            CleanupStatus.HideBusy();
            FindButton.IsEnabled = !_busy;
            UpdateTiles();
        }
    }

    private void ShowCandidates(CleanupList list, bool afterRemoval)
    {
        var before = _cleanupRows;
        _cleanupRows = [.. list.Candidates.Select(c => new CleanupRow(c))];
        if (afterRemoval)
        {
            // WHY: the default ticks would tick again rows the user had unticked, and a second "Remove selected"
            // would remove them. A package still listed keeps the user's choice; one new to the list (e.g. older
            // now that a newer one stayed) starts unticked, the user has not looked at it yet.
            foreach (var row in _cleanupRows)
            {
                row.Selected = before.FirstOrDefault(b => b.Candidate.SameAs(row.Candidate))?.Selected ?? false;
            }
        }

        _packageCount = list.PackageCount;
        _cleanupRead = true;
        ApplyCleanupFilter();
        if (list.Unread.Count > 0 && !(afterRemoval && CleanupStatus.HasResult))
        {
            ShowCleanupResult(
                InfoBarSeverity.Warning,
                Strings.Get("Cleanup_UnreadTitle"),
                string.Join(" ", list.Unread.Select(u => Strings.Format("Cleanup_Unread", u.PublishedName, u.Error))));
        }
    }

    private void OnNotConnectedClick(object sender, RoutedEventArgs e) => ApplyCleanupFilter();

    private void OnCleanupRowClick(object sender, RoutedEventArgs e) => UpdateCleanupTotal();

    private void ApplyCleanupFilter()
    {
        var visible = VisibleCleanupRows;
        CleanupList.ItemsSource = visible;
        int hidden = _cleanupRows.Count - visible.Count;
        CleanupEmptyText.Text = Strings.Format("Cleanup_Empty", _packageCount)
            + (hidden > 0 ? " " + Strings.Format("Cleanup_EmptyHidden", hidden) : "");
        CleanupEmptyText.Visibility = _cleanupRead && visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateCleanupTotal();
    }

    private void UpdateCleanupTotal()
    {
        var visible = VisibleCleanupRows;
        var chosen = visible.Where(r => r.Selected == true).ToList();
        bool any = visible.Count > 0;
        CleanupTotalText.Text = any ? Strings.Format("Cleanup_Total", chosen.Count, Size(StoreCleanup.TotalSize(chosen.Select(r => r.Candidate)))) : "";
        CleanupIntroText.Visibility = Show(!_cleanupRead);
        NotConnectedBox.Visibility = Show(_cleanupRead);
        FindButton.Content = Strings.Get(_cleanupRead ? "Tools_ReadAgain" : "Cleanup_Find/Content");
        SetMain(FindButton, !any);
        RemoveButton.Visibility = Show(any);
        RemoveButton.IsEnabled = !_busy && chosen.Count > 0;
    }

    private async void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        var chosen = VisibleCleanupRows.Where(r => r.Selected == true).Select(r => r.Candidate).ToList();
        if (_busy || _finding || chosen.Count == 0 || !await ConfirmRemovalAsync(chosen))
        {
            return;
        }

        CleanupStatus.CloseResult();
        using var runLock = TakeLock((severity, title, message) => ShowCleanupResult(severity, title, message));
        if (runLock is null)
        {
            return;
        }

        SetBusy(CleanupStatus, Strings.Get("Cleanup_Removing"));
        bool notClosed = false;
        var runLog = new RunLog(LogKind.Cleanup, DateTimeOffset.UtcNow);
        CleanupStatus.ShowLog(runLog);
        foreach (var candidate in chosen)
        {
            var package = candidate.Package;
            runLog.Line($"Selected: {package.PublishedName} ({package.OriginalName}), {package.Inf.Provider} {package.Inf.DriverVersion}, {candidate.Reason}"
                + (candidate.NotConnectedDevices.Count > 0 ? $", not connected: {string.Join(", ", candidate.NotConnectedDevices.Select(d => d.DisplayName))}" : ""));
        }

        try
        {
            var progress = new Progress<UpdateEvent>(ev =>
            {
                if (LogLines.Event(ev) is { } line)
                {
                    runLog.Line(line);
                }

                if (RunText.RestorePoint(ev, out _) is { } text)
                {
                    CleanupStatus.BusyText = text;
                }
                else if (ev is PackageRemovalStarted started)
                {
                    CleanupStatus.BusyText = Strings.Format("Cleanup_RemovingOne", CleanupRow.NameOf(started.Candidate.Package));
                }
                else if (ev is RestorePointNotClosed)
                {
                    notClosed = true;
                }
            });
            var options = new UpdateOptions(AskWhenRestoreOff: (byPolicy, ct) =>
                RunDialogs.AskRestoreOffAsync(this, text => CleanupStatus.BusyText = text, byPolicy, ct, removal: true));
            var outcome = await StoreCleaner.RemoveAsync(chosen, options, progress, CancellationToken.None);
            foreach (var removal in outcome.Removals)
            {
                runLog.Line(LogLines.Removal(removal));
            }

            var (result, summary) = LogLines.Outcome(outcome, chosen.Count);
            runLog.Line($"Done: {summary}");
            AppLogs.Save(runLog, result, summary);
            ShowRemovalOutcome(outcome, notClosed);
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void handler; anything escaping it ends the app in the middle of a removal.
            AppLogs.SaveFailure(runLog, ex.Message);
            ShowCleanupResult(InfoBarSeverity.Error, Strings.Get("Cleanup_Failed"), ex.Message);
        }
        finally
        {
            SetBusy(CleanupStatus, null);
        }

        if (!Activity.CloseWhenDone)
        {
            Find(afterRemoval: true);
        }
    }

    private async Task<bool> ConfirmRemovalAsync(List<CleanupCandidate> chosen)
    {
        string body = Strings.Format("Cleanup_ConfirmBody", Size(StoreCleanup.TotalSize(chosen)));
        if (chosen.Any(c => c.Reason == CleanupReason.NotConnectedOnly))
        {
            body += "\n\n" + Strings.Get("Cleanup_ConfirmNotConnected");
        }

        var dialog = Dialogs.Create(
            XamlRoot,
            Strings.Format("Cleanup_ConfirmTitle", chosen.Count),
            Dialogs.Text(body),
            primary: Strings.Get("Cleanup_ConfirmButton"),
            secondary: null,
            close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        return !Dialogs.AnyOpen && await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private void ShowRemovalOutcome(CleanupOutcome outcome, bool notClosed)
    {
        if (outcome.Stop == UpdateStop.NoRestorePoint)
        {
            ShowCleanupResult(InfoBarSeverity.Error, Strings.Get("Cleanup_Failed"), Strings.Format("Cleanup_NoRestorePoint", outcome.RestorePointError ?? ""));
            return;
        }

        // WHY only here: a removal has no Stop button, so a cancel comes from the restore point question, before
        // anything was removed.
        if (outcome.Stop == UpdateStop.Cancelled && outcome.Removals.All(r => r.Result != PackageRemovalResult.Removed))
        {
            ShowCleanupResult(InfoBarSeverity.Informational, Strings.Get("Cleanup_NothingRemoved"), Strings.Get("Cleanup_Cancelled"));
            return;
        }

        var removed = outcome.Removals.Where(r => r.Result == PackageRemovalResult.Removed).Select(r => r.Candidate).ToList();
        var message = new StringBuilder(Strings.Format("Cleanup_RemovedBody", removed.Count, Size(StoreCleanup.TotalSize(removed))));
        foreach (var removal in outcome.Removals.Where(r => r.Result != PackageRemovalResult.Removed))
        {
            string name = CleanupRow.NameOf(removal.Candidate.Package);
            message.Append(' ').Append(removal.Result switch
            {
                PackageRemovalResult.InUse => Strings.Format("Cleanup_InUse", name, removal.Message ?? ""),
                PackageRemovalResult.Changed => Strings.Format("Cleanup_Changed", name),
                _ => Strings.Format("Cleanup_FailedOne", name, removal.Message ?? ""),
            });
        }

        if (outcome.RestartWindows)
        {
            message.Append(' ').Append(Strings.Get("Cleanup_RestartWindows"));
        }

        if (notClosed)
        {
            message.Append(' ').Append(Strings.Get("Warning_RestorePointNotClosed"));
        }

        bool all = removed.Count == outcome.Removals.Count && outcome.Stop == UpdateStop.Completed;
        ShowCleanupResult(
            all ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
            Strings.Get(all ? "Cleanup_Removed" : "Cleanup_PartlyRemoved"),
            message.ToString(),
            showRestart: outcome.RestartWindows);
    }

    private void ShowCleanupResult(InfoBarSeverity severity, string title, string message, bool showRestart = false) =>
        CleanupStatus.ShowResult(severity, title, message, showRestart);

    private static string Size(long bytes) => StoreCleanup.FormatSize(bytes, CultureInfo.CurrentCulture);
}
