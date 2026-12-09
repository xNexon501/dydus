using Dydus.Core.Hardware;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The Tools tab: devices that report a problem with the fixes for each, and old driver packages.</summary>
public sealed partial class ToolsPage : Page
{
    private bool _busy;
    private bool _loading;
    private TextBlock _busyText;

    public ToolsPage()
    {
        InitializeComponent();
        _busyText = BusyText;
    }

    /// <summary>
    /// Reads the devices again; called each time the tab is shown and by "Refresh". WHY not at startup: nothing is
    /// read about the PC until the user asks. It is a local SetupAPI read, never the network.
    /// </summary>
    internal void Load() => Load(afterFix: false);

    /// <param name="afterFix">
    /// Read after a fix: a read failure is added to the fix's result instead of replacing it (the result may say
    /// to restart Windows).
    /// </param>
    private async void Load(bool afterFix)
    {
        if (_busy || _loading)
        {
            return;
        }

        _loading = true;
        RefreshButton.IsEnabled = false;
        try
        {
            var present = await Task.Run(DeviceScanner.Scan);
            ShowList(DeviceFixes.Problems(present), present);
        }
        catch (Exception ex)
        {
            // WHY every exception: this runs from a tab switch without an await; anything escaping would end the app.
            string failure = Strings.Format("Tools_ReadFailed", ex.Message);
            if (afterFix && ResultBar.IsOpen)
            {
                ResultBar.Message += " " + failure;
            }
            else
            {
                ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), failure);
            }
        }
        finally
        {
            _loading = false;
            RefreshButton.IsEnabled = !_busy;
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        ResultBar.IsOpen = false;
        Load();
    }

    private async void OnFixClick(object sender, RoutedEventArgs e)
    {
        // WHY also while the driver store is read: the fix's busy state would hide that read's progress.
        if (_busy || _finding || sender is not FrameworkElement { DataContext: ProblemRow row, Tag: string tag }
            || !Enum.TryParse(tag, out DeviceFix fix))
        {
            return;
        }

        var device = row.Device;
        if (!await ConfirmAsync(fix, device.DisplayName))
        {
            return;
        }

        if (fix == DeviceFix.RestartWindows)
        {
            RunDialogs.Restart(message => ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), message));
            return;
        }

        ResultBar.IsOpen = false;
        using var runLock = TakeLock((severity, title, message) => ShowResult(severity, title, message));
        if (runLock is null)
        {
            return;
        }

        SetBusy(true, Strings.Format(fix switch
        {
            DeviceFix.Enable => "Tools_Enabling",
            DeviceFix.RestartDevice => "Tools_Restarting",
            _ => "Tools_Reinstalling",
        }, device.DisplayName));
        var runLog = new RunLog(LogKind.Fix, DateTimeOffset.UtcNow);
        FixLogView.Attach(runLog);
        FixLogView.Visibility = Visibility.Visible;
        runLog.Line($"{fix}: {device.DisplayName} ({device.InstanceId}), problem code {device.ProblemCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}, driver {(device.Driver is { } driver ? DeviceFixer.Describe(driver) : "none")}");
        try
        {
            var outcome = await Task.Run(() => DeviceFixer.Run(device.InstanceId, fix));
            runLog.Line(LogLines.Fix(outcome));
            if (LogLines.FixDriverChange(outcome) is { } change)
            {
                runLog.Line(change);
            }

            // WHY these two only: the same results the CLI ends with exit code 0.
            AppLogs.Save(runLog, outcome.Result is DeviceFixResult.Works or DeviceFixResult.RestartWindows ? LogResult.Succeeded : LogResult.Failed, LogLines.Fix(outcome));
            ShowOutcome(outcome, fix, device.DisplayName);
        }
        catch (Exception ex)
        {
            // WHY every exception: this is an async void handler, so anything escaping it ends the app right after
            // a device was changed, without showing what happened to it.
            AppLogs.SaveFailure(runLog, ex.Message);
            ShowResult(InfoBarSeverity.Error, Strings.Get("Tools_Failed"), ex.Message);
        }
        finally
        {
            SetBusy(false, "");
        }

        // The window was closed during the fix and closes now: no new read of a window that is going away.
        if (!Activity.CloseWhenDone)
        {
            Load(afterFix: true);
        }
    }

    private async Task<bool> ConfirmAsync(DeviceFix fix, string name)
    {
        string key = fix switch
        {
            DeviceFix.Enable => "Tools_ConfirmEnable",
            DeviceFix.RestartDevice => "Tools_ConfirmRestart",
            DeviceFix.ReinstallDriver => "Tools_ConfirmReinstall",
            _ => "Tools_ConfirmRestartWindows",
        };
        var dialog = Dialogs.Create(
            XamlRoot,
            Strings.Get(key + "Title"),
            Dialogs.Text(Strings.Format(key + "Body", name)),
            primary: Strings.Get(key + "Button"),
            secondary: null,
            close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = fix == DeviceFix.RestartWindows ? ContentDialogButton.Close : ContentDialogButton.Primary;
        return !Dialogs.AnyOpen && await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private void ShowOutcome(DeviceFixOutcome outcome, DeviceFix fix, string name)
    {
        switch (outcome.Result)
        {
            case DeviceFixResult.Works:
                ShowResult(InfoBarSeverity.Success, Strings.Get("Tools_Works"), Strings.Format("Tools_WorksBody", name));
                break;
            case DeviceFixResult.StillProblem:
                ShowResult(InfoBarSeverity.Warning, Strings.Get("Tools_StillProblem"), Strings.Format("Tools_StillProblemBody", name, outcome.Message ?? ""));
                break;
            case DeviceFixResult.RestartWindows:
                ShowResult(InfoBarSeverity.Warning, Strings.Get("Tools_RestartToFinish"), Strings.Format("Tools_RestartToFinishBody", name), showRestart: true);
                break;
            case DeviceFixResult.NotBack:
                ShowResult(InfoBarSeverity.Warning, Strings.Get("Tools_NotBack"), Strings.Format("Tools_NotBackBody", name), showRestart: true);
                break;
            default:
                // NotAllowed (the device changed since the list was read) or Failed: the engine's own text. A failed
                // reinstall can leave the device uninstalled; a Windows restart finds it again.
                bool gone = fix == DeviceFix.ReinstallDriver && outcome.Result == DeviceFixResult.Failed && outcome.Device is null;
                ShowResult(InfoBarSeverity.Error, Strings.Get("Tools_Failed"), outcome.Message ?? "", showRestart: gone);
                break;
        }

        if (outcome.DriverBefore is { } before && outcome.Device?.Driver is { } now)
        {
            ResultBar.Message += " " + Strings.Format("Tools_DriverChanged", DeviceFixer.Describe(now), DeviceFixer.Describe(before));
        }
    }

    private void OnRestartClick(object sender, RoutedEventArgs e) =>
        RunDialogs.Restart(message => ShowResult(InfoBarSeverity.Error, Strings.Get("Error_Title"), message));

    /// <summary>
    /// The run lock, or null after showing why not with <paramref name="show"/> (another run holds it, or the work
    /// folder can't be trusted).
    /// </summary>
    private static FileStream? TakeLock(Action<InfoBarSeverity, string, string> show)
    {
        try
        {
            if (RunLock.TryTake() is { } runLock)
            {
                return runLock;
            }

            show(InfoBarSeverity.Error, Strings.Get("Error_Title"), Strings.Get("Error_LockHeld"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // WHY caught here: this runs in a UI event handler, where an exception would end the app.
            show(InfoBarSeverity.Error, Strings.Get("Error_Title"), ex.Message);
        }

        return null;
    }

    private void ShowList(IReadOnlyList<Device> problems, IReadOnlyCollection<Device> present)
    {
        ProblemList.ItemsSource = problems.Select(d => new ProblemRow(d, present)).ToList();
        EmptyText.Visibility = problems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>The window was closed during a fix: say it will close when the fix ends.</summary>
    internal void ShowClosingNote()
    {
        if (_busy && !_busyText.Text.EndsWith(Strings.Get("Restore_ClosingNote"), StringComparison.Ordinal))
        {
            _busyText.Text += " " + Strings.Get("Restore_ClosingNote");
        }
    }

    /// <param name="cleanup">The text goes next to the old driver packages instead of the devices with problems.</param>
    private void SetBusy(bool busy, string text, bool cleanup = false)
    {
        _busy = busy;
        Activity.Fixing = busy;
        _busyText = cleanup ? CleanupBusyText : BusyText;
        _busyText.Text = text;
        BusyPanel.Visibility = busy && !cleanup ? Visibility.Visible : Visibility.Collapsed;
        CleanupBusyPanel.Visibility = (busy && cleanup) || _finding ? Visibility.Visible : Visibility.Collapsed;

        // WHY disable both lists: one fix or removal at a time (both change devices), and the rows are read again
        // when it ends.
        ProblemList.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        CleanupList.IsEnabled = !busy;
        FindButton.IsEnabled = !busy && !_finding;
        NotConnectedBox.IsEnabled = !busy;
        UpdateCleanupTotal();
        if (busy && Activity.CloseWhenDone)
        {
            ShowClosingNote();
        }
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
