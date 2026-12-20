using System.Globalization;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The Tools tab, "Devices with problems": devices that report a problem, with the fixes for each.</summary>
public sealed partial class ToolsPage : Page
{
    /// <summary>WHY a limit: a driver DYDUŚ installed long ago may well have a newer one by now.</summary>
    private static readonly TimeSpan _recentInstall = TimeSpan.FromDays(30);

    /// <summary>A device fix or a package removal runs; one at a time, both change devices.</summary>
    private bool _busy;
    private bool _loading;

    /// <summary>Devices with a problem at the last read; null before it.</summary>
    private int? _problemCount;

    public ToolsPage()
    {
        InitializeComponent();
        SetUpTools();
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
            var present = await Task.Run(EngineCalls.Current.Scan);
            var problems = DeviceFixes.Problems(present);
            ShowList(problems, present, problems.Any(DeviceFixes.SuggestDriverCheck) ? ReadHistory() : InstallHistory.Empty);
        }
        catch (Exception ex)
        {
            // WHY every exception: this runs from a tab switch without an await; anything escaping would end the app.
            string failure = Strings.Format("Tools_ReadFailed", ex.Message);
            if (afterFix && ProblemsStatus.HasResult)
            {
                ProblemsStatus.AddToResult(failure);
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
        ProblemsStatus.CloseResult();
        Load();
    }

    private async void OnFixClick(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not FrameworkElement { DataContext: ProblemRow row, Tag: string tag }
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

        ProblemsStatus.CloseResult();
        using var runLock = TakeLock((severity, title, message) => ShowResult(severity, title, message));
        if (runLock is null)
        {
            return;
        }

        SetBusy(ProblemsStatus, Strings.Format(fix switch
        {
            DeviceFix.Enable => "Tools_Enabling",
            DeviceFix.RestartDevice => "Tools_Restarting",
            _ => "Tools_Reinstalling",
        }, device.DisplayName));
        var runLog = new RunLog(LogKind.Fix, DateTimeOffset.UtcNow);
        ProblemsStatus.ShowLog(runLog);
        runLog.Line($"{fix}: {device.DisplayName} ({device.InstanceId}), problem code {device.ProblemCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}, driver {(device.Driver is { } driver ? DeviceFixer.Describe(driver) : "none")}");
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
            SetBusy(ProblemsStatus, null);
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
            ProblemsStatus.AddToResult(Strings.Format("Tools_DriverChanged", DeviceFixer.Describe(now), DeviceFixer.Describe(before)));
        }
    }

    /// <summary>
    /// The run lock, or null after showing why not with <paramref name="show"/> (another run holds it, or the work
    /// folder can't be trusted).
    /// </summary>
    private static IDisposable? TakeLock(Action<InfoBarSeverity, string, string> show)
    {
        try
        {
            if (EngineCalls.Current.TakeRunLock() is { } runLock)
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

    /// <summary>
    /// What DYDUŚ installed, for the hint on a device whose new driver does not work. Empty when it can't be read now: a
    /// missing hint is no reason for an error here. WHY under the run lock: a run saves the history by replacing the
    /// file, which fails while it is open here. WHY on the UI thread (a few ms): nothing the user clicks meanwhile can
    /// then find the lock taken and say that another run is in progress.
    /// </summary>
    private static InstallHistory ReadHistory()
    {
        try
        {
            using var runLock = EngineCalls.Current.TakeRunLock();
            return runLock is not null && EngineCalls.Current.OpenHistory(out _) is { } file ? file.Current : InstallHistory.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return InstallHistory.Empty;
        }
    }

    private void ShowList(IReadOnlyList<Device> problems, IReadOnlyCollection<Device> present, InstallHistory history)
    {
        ProblemList.ItemsSource = problems.Select(d => new ProblemRow(d, present, DriverHint(d, history))).ToList();
        EmptyText.Visibility = Show(problems.Count == 0);
        _problemCount = problems.Count;
        UpdateTiles();
    }

    /// <summary>
    /// What to try when a driver is the problem. WHY not always "a newer driver may fix this": when DYDUŚ installed the
    /// driver just now, it is the newest one there is, and going back is what can help.
    /// </summary>
    private static string DriverHint(Device device, InstallHistory history)
    {
        if (Rollback.InstalledNow(history, device) is not { } entry || DateTimeOffset.UtcNow - entry.Time > _recentInstall)
        {
            return Strings.Get("Tools_HintDriver");
        }

        bool restorable = Rollback.CanRollBack(history, entry);
        if (!restorable && entry.Source.StartsWith(ReinstallBackup.SourceName, StringComparison.Ordinal))
        {
            // Put back from a driver backup: an older driver on purpose, nothing newer was looked for.
            return Strings.Get("Tools_HintDriver");
        }

        string when = entry.Time.ToLocalTime().ToString("d", CultureInfo.CurrentCulture);
        return Strings.Format(restorable ? "Tools_HintRestore" : "Tools_HintNewest", when);
    }

    /// <summary>The window was closed during a fix or a removal: say it will close when that ends.</summary>
    internal void ShowClosingNote()
    {
        string note = Strings.Get("Restore_ClosingNote");
        foreach (var status in new[] { ProblemsStatus, CleanupStatus })
        {
            if (status.IsBusy && !status.BusyText.EndsWith(note, StringComparison.Ordinal))
            {
                status.BusyText += " " + note;
            }
        }
    }

    /// <summary>A device fix or a package removal starts, or ends when <paramref name="text"/> is null.</summary>
    private void SetBusy(ToolStatus status, string? text)
    {
        _busy = text is not null;
        Activity.Fixing = _busy;
        if (text is null)
        {
            status.HideBusy();
        }
        else
        {
            status.ShowBusy(text);
        }

        // WHY disable both lists: one fix or removal at a time (both change devices), and the rows are read again
        // when it ends.
        ProblemList.IsEnabled = !_busy;
        RefreshButton.IsEnabled = !_busy;
        CleanupList.IsEnabled = !_busy;
        FindButton.IsEnabled = !_busy && !_finding;
        NotConnectedBox.IsEnabled = !_busy;
        UpdateCleanupTotal();
        UpdateTiles();
        if (_busy && Activity.CloseWhenDone)
        {
            ShowClosingNote();
        }
    }

    private void ShowResult(InfoBarSeverity severity, string title, string message, bool showRestart = false) =>
        ProblemsStatus.ShowResult(severity, title, message, showRestart);
}
