using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Dydus.App;

/// <summary>What "Driver backup" and "PC without internet" share: one step at a time, its busy line, the folder picker.</summary>
public sealed partial class ToolsPage
{
    private CancellationTokenSource? _folderCancel;
    private TaskCompletionSource? _folderDone;
    private ToolStatus? _folderStatus;

    /// <summary>Whether the Drivers tab can open a folder now; set by the window.</summary>
    internal Func<bool> CanOpenFolder { get; set; } = () => true;

    private bool FolderBusy => _folderDone is not null;

    /// <summary>
    /// Stops a running backup, check or download; the task completes once it has ended (a package or a backup half
    /// written to the folder is removed). Null when none runs.
    /// </summary>
    internal Task? StopFolderStep()
    {
        if (_folderDone is not { } done || _folderStatus is not { } status)
        {
            return null;
        }

        status.ShowStopping();
        _folderCancel?.Cancel();
        return done.Task;
    }

    private void OnFolderRowClick(object sender, RoutedEventArgs e)
    {
        UpdateOfflineTotal();
        UpdateBackupTotal();
    }

    /// <summary>Runs one step with the busy line (and Stop when <paramref name="stoppable"/>); one step at a time.</summary>
    private async Task RunStepAsync(ToolStatus status, string busyText, bool stoppable, Func<CancellationToken, Task> work)
    {
        using var cancel = new CancellationTokenSource();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _folderCancel = cancel;
        _folderDone = done;
        _folderStatus = status;
        Activity.UsingFolder = true;
        SetFolderBusy(status, busyText, stoppable);
        try
        {
            await work(cancel.Token);
        }
        finally
        {
            _folderCancel = null;
            _folderDone = null;
            _folderStatus = null;
            Activity.UsingFolder = false;
            SetFolderBusy(status, null, stoppable: false);
            done.SetResult();
        }
    }

    /// <param name="text">What the step does; null when it ended.</param>
    private void SetFolderBusy(ToolStatus status, string? text, bool stoppable)
    {
        bool busy = text is not null;
        if (text is null)
        {
            status.HideBusy();
        }
        else
        {
            status.ShowBusy(text, stoppable);
        }

        SaveListButton.IsEnabled = !busy;
        DownloadForButton.IsEnabled = !busy;
        InstallFromButton.IsEnabled = !busy;
        OfflineContinueButton.IsEnabled = !busy;
        OfflineList.IsEnabled = !busy;
        BackupFindButton.IsEnabled = !busy;
        BackupRestoreButton.IsEnabled = !busy;
        BackupConnectedList.IsEnabled = !busy;
        BackupNotConnectedList.IsEnabled = !busy;
        UpdateOfflineTotal();
        UpdateBackupTotal();
        UpdateTiles();
    }

    /// <summary>Says so when the Drivers tab can't take a folder now (a check or an update runs).</summary>
    private bool DriversTabBusy(ToolStatus status)
    {
        if (CanOpenFolder())
        {
            return false;
        }

        status.ShowResult(InfoBarSeverity.Warning, Strings.Get("Offline_DriversBusyTitle"), Strings.Get("Offline_DriversBusy"));
        return true;
    }

    /// <summary>The folder the user picks, or null when the dialog was cancelled.</summary>
    private async Task<string?> PickFolderAsync(ToolStatus status, string titleKey)
    {
        // WHY this picker: the older Windows.Storage.Pickers one does not open in an app running as administrator.
        var picker = new FolderPicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
        {
            Title = Strings.Get(titleKey),
            SuggestedStartLocation = PickerLocationId.ComputerFolder,
        };
        try
        {
            return await picker.PickSingleFolderAsync() is { Path: { Length: > 0 } picked } ? picked : null;
        }
        catch (Exception ex)
        {
            // WHY every exception: called from async void handlers; a picker that can't open must not end the app.
            status.ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), ex.Message);
            return null;
        }
    }
}
