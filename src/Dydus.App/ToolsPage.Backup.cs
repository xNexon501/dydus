using Dydus.Core.DriverPackages;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>A driver backup the user chose to restore from.</summary>
/// <param name="HasOlder">The picked folder holds older backups too; this one is the newest.</param>
internal sealed record BackupToOpen(string Folder, bool HasOlder);

/// <summary>
/// The Tools tab, "Driver backup": (1) before a Windows reinstall, save the drivers this PC uses into a
/// folder on a USB stick or another drive, (2) after it, open that folder on the Drivers tab and install as usual.
/// </summary>
public sealed partial class ToolsPage
{
    private List<BackupRow> _backupRows = [];
    private BackupList? _backup;

    /// <summary>The user opened a driver backup to restore from; the Drivers tab takes it.</summary>
    internal event EventHandler<BackupToOpen>? OpenBackupRequested;

    private void OnBackupStepChecked(object sender, RoutedEventArgs e) => UpdateBackupTotal();

    /// <summary>Reads the driver store and the devices. Only on a click, like the old driver packages: a local read.</summary>
    private async void OnBackupFindClick(object sender, RoutedEventArgs e)
    {
        if (FolderBusy)
        {
            return;
        }

        BackupStatus.CloseResult();
        BackupStatus.HideLog();
        ShowBackupRows(null);
        try
        {
            await RunStepAsync(BackupStatus, Strings.Get("Cleanup_Finding"), stoppable: false, async _ => ShowBackupRows(await Task.Run(() => ReinstallBackup.Find(ReadPlatform(SystemInfoReader.Read())))));
            if (_backup is { Unread: { Count: > 0 } unread })
            {
                ShowBackupResult(InfoBarSeverity.Warning, Strings.Get("Cleanup_UnreadTitle"), UnreadText(unread));
            }
            else if (_backupRows.Count == 0)
            {
                ShowBackupResult(InfoBarSeverity.Informational, Strings.Get("Backup_EmptyTitle"), Strings.Get("Backup_Empty"));
            }
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void handler; anything escaping it would end the app.
            ShowBackupResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Cleanup_ReadFailed", ex.Message));
        }
    }

    private void ShowBackupRows(BackupList? list)
    {
        _backup = list;
        _backupRows = [.. (list?.Choice.Items ?? []).Select(i => new BackupRow(i))];
        BackupConnectedList.ItemsSource = _backupRows.Where(r => r.Item.Connected).ToList();
        var notConnected = _backupRows.Where(r => !r.Item.Connected).ToList();
        BackupNotConnectedList.ItemsSource = notConnected;
        BackupNotConnectedTitle.Visibility = notConnected.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateBackupTotal();
    }

    private void UpdateBackupTotal()
    {
        var chosen = _backupRows.Where(r => r.Selected == true).ToList();
        bool saving = BackupStep1.IsChecked == true;
        bool any = _backupRows.Count > 0;
        BackupStep1Text.Visibility = Show(saving && !any);
        BackupStep2Text.Visibility = Show(!saving);
        BackupFound.Visibility = Show(saving && any);
        BackupFindButton.Visibility = Show(saving);
        BackupFindButton.Content = Strings.Get(any ? "Tools_ReadAgain" : "Backup_Find/Content");
        SetMain(BackupFindButton, !any);
        BackupSaveButton.Visibility = Show(saving && any);
        BackupRestoreButton.Visibility = Show(!saving);
        BackupTotalText.Text = !saving || !any ? "" : Strings.Format(chosen.Any(r => r.Bytes is null) ? "Offline_TotalAtLeast" : "Offline_Total", chosen.Count, Size(chosen.Sum(r => r.Bytes ?? 0)));
        BackupSaveButton.IsEnabled = !FolderBusy && chosen.Count > 0;
    }

    private async void OnBackupSaveClick(object sender, RoutedEventArgs e)
    {
        var rows = _backupRows.Where(r => r.Selected == true).ToList();
        if (FolderBusy || _backup is not { } list || rows.Count == 0 || await PickFolderAsync(BackupStatus, "Backup_PickSave") is not { } picked)
        {
            return;
        }

        // WHY the run lock: an update or a cleanup meanwhile would change the driver store the drivers are read from.
        BackupStatus.CloseResult();
        using var runLock = TakeLock(ShowBackupResult);
        if (runLock is null)
        {
            return;
        }

        var runLog = new RunLog(LogKind.Backup, DateTimeOffset.UtcNow);
        BackupStatus.ShowLog(runLog);
        runLog.Line($"Saving {rows.Count} drivers into a new backup folder in {picked}");
        foreach (var omission in list.Choice.Omissions)
        {
            runLog.Line(LogLines.LeftOut(omission));
        }

        foreach (var unread in list.Unread)
        {
            runLog.Line($"Could not be read, so it is not in the list: {unread.PublishedName}: {unread.Error}");
        }

        ClearBackupStatus();
        try
        {
            await RunStepAsync(BackupStatus, Strings.Get("Backup_Saving"), stoppable: true, async ct =>
            {
                // Every driver is checked first, then copied, then read back: three steps of the bar each.
                BackupStatus.ShowProgress(0, rows.Count * 3);
                var progress = new Progress<UpdateEvent>(ev =>
                {
                    if (LogLines.Event(ev) is { } line)
                    {
                        runLog.Line(line);
                    }

                    OnBackupEvent(rows, ev);
                });
                var system = await Task.Run(SystemInfoReader.Read, CancellationToken.None);
                var platform = ReadPlatform(system);
                string readme = Strings.Get("Backup_Readme");
                var outcome = await ReinstallBackup.SaveAsync(picked, [.. rows.Select(r => r.Item)], readme, system, platform, progress, ct);
                ShowBackupOutcome(runLog, rows, list.Unread, outcome);
            });
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void handler (a full or read-only stick, or one pulled out).
            AppLogs.SaveFailure(runLog, ex.Message);
            ClearBackupStatus();
            bool badDrive = ex is DriveReadBackException;
            ShowBackupResult(InfoBarSeverity.Error, Strings.Get(badDrive ? "Drive_BadTitle" : "Error_Title"), badDrive ? Strings.Get("Drive_Bad") : Strings.Format("Backup_SaveFailed", ex.Message));
        }
    }

    private void OnBackupEvent(List<BackupRow> rows, UpdateEvent e)
    {
        // WHY only while it runs and is not stopping: a late event must not replace "Stopping..." or a final status.
        if (!FolderBusy || BackupStatus.IsStopping)
        {
            return;
        }

        switch (e)
        {
            case BackupChecking c:
                BackupStatus.BusyText = Strings.Format("Backup_Checking", c.Index + 1, c.Count);
                BackupStatus.ShowProgress(c.Index, c.Count * 3);
                break;
            case BackupCopying c:
                BackupStatus.BusyText = Strings.Format("Backup_Copying", c.Index + 1, c.Count, rows[c.Index].Name);
                BackupStatus.ShowProgress(c.Count + c.Index, c.Count * 3);
                break;
            case BackupReadingBack r:
                BackupStatus.BusyText = Strings.Format("Backup_ReadingBack", r.Index + 1, r.Count);
                BackupStatus.ShowProgress((r.Count * 2) + r.Index, r.Count * 3);
                break;
            case BackupEntryDone d:
                ShowBackupEntry(rows[d.Index], d.Entry);
                break;
        }
    }

    private static void ShowBackupEntry(BackupRow row, BackupSaveEntry entry)
    {
        if (entry.Saved is null)
        {
            row.SetStatus(Strings.Format("Offline_RowFailed", entry.Message ?? ""), problem: true);
        }
        else if (entry.AddonProblems.Count > 0)
        {
            row.SetStatus(Strings.Format("Backup_RowAddonFailed", string.Join(", ", entry.AddonProblems.Select(p => $"{p.Package.OriginalName} ({p.Reason})"))), problem: true);
        }
        else
        {
            row.SetStatus(Strings.Get("Offline_RowSaved"));
        }
    }

    private void ShowBackupOutcome(RunLog runLog, List<BackupRow> rows, IReadOnlyList<UnreadPackage> unread, BackupSaveOutcome outcome)
    {
        if (outcome.Cancelled)
        {
            AppLogs.Save(runLog, LogResult.Cancelled, "stopped, the unfinished backup folder was removed");
            ClearBackupStatus();
            ShowBackupResult(InfoBarSeverity.Informational, Strings.Get("Backup_StoppedTitle"), Strings.Get("Backup_Stopped"));
            return;
        }

        // WHY all of them here: Stop pressed too late to stop anything hides the events after it.
        for (int i = 0; i < rows.Count; i++)
        {
            ShowBackupEntry(rows[i], outcome.Entries[i]);
        }

        int saved = outcome.Entries.Count(e => e.Saved is not null);
        bool all = saved == rows.Count && unread.Count == 0 && outcome.Entries.All(e => e.AddonProblems.Count == 0);
        string summary = $"{saved} of {rows.Count} drivers saved" + (outcome.Folder is { } path ? $" in {path}" : "");
        AppLogs.Save(runLog, all ? LogResult.Succeeded : LogResult.Failed, summary);
        if (outcome.Folder is not { } folder)
        {
            ShowBackupResult(InfoBarSeverity.Error, Strings.Get("Offline_NothingSavedTitle"), Strings.Get("Backup_NothingSaved"));
            return;
        }

        bool onWindowsDrive = ReinstallBackup.IsOnWindowsDrive(folder);
        ShowBackupResult(
            all && !onWindowsDrive ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
            Strings.Get(all ? "Backup_SavedTitle" : "Backup_PartlySavedTitle"),
            Strings.Format("Backup_Saved", saved, rows.Count, Size(outcome.Entries.Sum(e => e.Bytes)), folder)
                + " " + Strings.Get(onWindowsDrive ? "Backup_SavedOnWindowsDrive" : "Backup_SavedNext")
                + (outcome.NetworkFolder is { } network ? " " + Strings.Format("Backup_SavedNetwork", network) : "")
                + (unread.Count > 0 ? " " + UnreadText(unread) : ""));
    }

    /// <summary>WHY said on the screen: the driver of a device in use may be among them, and the list can't show it.</summary>
    private static string UnreadText(IReadOnlyList<UnreadPackage> unread) =>
        Strings.Format("Backup_Unread", string.Join(", ", unread.Select(u => Strings.Format("Cleanup_Unread", u.PublishedName, u.Error))));

    private static TargetPlatform ReadPlatform(SystemInfo system) =>
        TargetPlatform.FromSystemInfo(system) ?? throw new PlatformNotSupportedException(Strings.Format("Error_Architecture", system.Architecture));

    private void ClearBackupStatus()
    {
        foreach (var row in _backupRows)
        {
            row.ClearStatus();
        }
    }

    private async void OnBackupRestoreClick(object sender, RoutedEventArgs e)
    {
        if (FolderBusy || await PickFolderAsync(BackupStatus, "Backup_PickRestore") is not { } picked)
        {
            return;
        }

        IReadOnlyList<string> folders;
        try
        {
            folders = await Task.Run(() => ReinstallBackup.FindFolders(picked));
        }
        catch (Exception ex)
        {
            ShowBackupResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Format("Error_OfflineFolder", ex.Message));
            return;
        }

        if (folders.Count == 0)
        {
            ShowBackupResult(InfoBarSeverity.Warning, Strings.Get("Backup_NoneTitle"), Strings.Format("Backup_None", picked));
            return;
        }

        if (DriversTabBusy(BackupStatus))
        {
            return;
        }

        BackupStatus.CloseResult();
        OpenBackupRequested?.Invoke(this, new BackupToOpen(folders[0], folders.Count > 1));
    }

    private void ShowBackupResult(InfoBarSeverity severity, string title, string message) =>
        BackupStatus.ShowResult(severity, title, message);
}
