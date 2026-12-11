using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace Dydus.App;

/// <summary>What "Driver backup" and "PC without internet" share: one step at a time, its busy line, the folder picker.</summary>
public sealed partial class ToolsPage
{
    private CancellationTokenSource? _folderCancel;
    private TaskCompletionSource? _folderDone;
    private FolderStep? _folderStep;

    /// <summary>The controls of the section a step belongs to.</summary>
    private sealed record FolderStep(FrameworkElement Panel, TextBlock Text, Button Stop, InfoBar Result);

    /// <summary>Whether the Drivers tab can open a folder now; set by the window.</summary>
    internal Func<bool> CanOpenFolder { get; set; } = () => true;

    private bool FolderBusy => _folderDone is not null;

    private void OnFolderStopClick(object sender, RoutedEventArgs e) => StopFolderStep();

    /// <summary>
    /// Stops a running backup, check or download; the task completes once it has ended (a package or a backup half
    /// written to the folder is removed). Null when none runs.
    /// </summary>
    internal Task? StopFolderStep()
    {
        if (_folderDone is not { } done || _folderStep is not { } step)
        {
            return null;
        }

        step.Stop.IsEnabled = false;
        step.Text.Text = Strings.Get("Offline_Stopping");
        _folderCancel?.Cancel();
        return done.Task;
    }

    private void OnFolderRowClick(object sender, RoutedEventArgs e)
    {
        UpdateOfflineTotal();
        UpdateBackupTotal();
    }

    /// <summary>Runs one step with the busy line (and Stop when <paramref name="stoppable"/>); one step at a time.</summary>
    private async Task RunStepAsync(FolderStep step, string busyText, bool stoppable, Func<CancellationToken, Task> work)
    {
        using var cancel = new CancellationTokenSource();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _folderCancel = cancel;
        _folderDone = done;
        _folderStep = step;
        Activity.UsingFolder = true;
        SetFolderBusy(step, true, busyText, stoppable);
        try
        {
            await work(cancel.Token);
        }
        finally
        {
            _folderCancel = null;
            _folderDone = null;
            _folderStep = null;
            Activity.UsingFolder = false;
            SetFolderBusy(step, false, "", stoppable: false);
            done.SetResult();
        }
    }

    private void SetFolderBusy(FolderStep step, bool busy, string text, bool stoppable)
    {
        step.Text.Text = text;
        step.Panel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        step.Stop.Visibility = busy && stoppable ? Visibility.Visible : Visibility.Collapsed;
        step.Stop.IsEnabled = true;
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
        if (busy)
        {
            BringIntoView(step.Panel);
        }
    }

    private void ShowStepResult(FolderStep step, InfoBarSeverity severity, string title, string message)
    {
        step.Result.Severity = severity;
        step.Result.Title = title;
        step.Result.Message = message;
        step.Result.IsOpen = true;
        BringIntoView(step.Result);
    }

    /// <summary>WHY deferred: the element was just made visible and has no place on the page before the next layout.</summary>
    private void BringIntoView(FrameworkElement element) =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true }));

    /// <summary>Says so when the Drivers tab can't take a folder now (a check or an update runs).</summary>
    private bool DriversTabBusy(FolderStep step)
    {
        if (CanOpenFolder())
        {
            return false;
        }

        ShowStepResult(step, InfoBarSeverity.Warning, Strings.Get("Offline_DriversBusyTitle"), Strings.Get("Offline_DriversBusy"));
        return true;
    }

    /// <summary>The folder the user picks, or null when the dialog was cancelled.</summary>
    private async Task<string?> PickFolderAsync(FolderStep step, string titleKey)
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
            ShowStepResult(step, InfoBarSeverity.Error, Strings.Get("Error_Title"), ex.Message);
            return null;
        }
    }
}
