using System.Globalization;
using Dydus.Core.Logging;
using Dydus.Engine;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Dydus.App;

/// <summary>The checking panel: the steps of a check and its details log.</summary>
public sealed partial class DriversPage
{
    /// <summary>The steps of the scan and update check, kept to update them from the engine's events.</summary>
    private sealed class ScanSteps(CheckSteps view, CheckStep scan, CheckStep windowsUpdate, CheckStep catalog, CheckStep graphics)
    {
        public CheckSteps View { get; } = view;

        public CheckStep Scan { get; } = scan;

        public CheckStep WindowsUpdate { get; } = windowsUpdate;

        public CheckStep Catalog { get; } = catalog;

        public CheckStep Graphics { get; } = graphics;

        /// <summary>Added when the PC maker's catalog is read; not every PC has one.</summary>
        public CheckStep? Oem { get; set; }

        /// <summary>Added when AMD's chipset package is checked (AMD desktops only).</summary>
        public CheckStep? Amd { get; set; }
    }

    private sealed record AcerSteps(CheckSteps View, CheckStep Download, CheckStep Read, CheckStep Unpack);

    private readonly DispatcherQueueTimer _stepTimer;
    private CheckSteps? _steps;

    private ScanSteps ShowScanSteps()
    {
        var catalog = CheckSteps.Step("Step_Catalog", "Microsoft Update Catalog");
        var view = ShowSteps(
            "Check_Title",
            main: catalog,
            CheckSteps.Step("Step_Scan", "device scan"),
            CheckSteps.Step("Step_WindowsUpdate", "Windows Update"),
            catalog,
            CheckSteps.Step("Step_Graphics", "graphics cards"));
        return new ScanSteps(view, view.Items[0], view.Items[1], view.Items[2], view.Items[3]);
    }

    private AcerSteps ShowAcerSteps()
    {
        var download = CheckSteps.Step("Step_AcerDownload", "download", "Ring_Megabytes");
        var view = ShowSteps(
            "Check_AcerTitle",
            main: download,
            download,
            CheckSteps.Step("Step_AcerRead", "reading"),
            CheckSteps.Step("Step_AcerUnpack", "unpacking"));
        return new AcerSteps(view, view.Items[0], view.Items[1], view.Items[2]);
    }

    /// <summary>Shows the checking panel with these steps and an empty log.</summary>
    /// <param name="main">See <see cref="CheckSteps.Main"/>.</param>
    private CheckSteps ShowSteps(string titleKey, CheckStep? main, params CheckStep[] steps)
    {
        var view = new CheckSteps(steps) { Main = main };
        _steps = view;
        _lastChecked = "";
        ShowCheckLog(false);
        CheckTitle.Text = Strings.Get(titleKey);
        StepsList.ItemsSource = view.Items;

        // WHY a check's late lines can't reach the next one: each check has its own log, and this shows only the newest.
        CheckLog.Attach(view.RunLog);
        CancelCheckButton.IsEnabled = CancelCheckButton2.IsEnabled = true;
        ShowRing();
        Show(CheckingPanel);
        FocusOn(CancelCheckButton);
        _stepTimer.Start();
        return view;
    }

    /// <summary>
    /// The engine's log callback. WHY through the dispatcher: the engine calls it on worker threads; queued on the UI
    /// thread, its lines keep their order with the progress events, which take the same queue.
    /// </summary>
    private Action<string> LogTo(CheckSteps view) => line => DispatcherQueue.TryEnqueue(() => view.Log(line));

    /// <summary>
    /// The end of a check in its log: the notes (a source that failed or has no catalog, offers left out) that have no
    /// device row of their own, then the counts.
    /// </summary>
    /// <param name="cardFailed">A graphics card could not be checked, in the same scan.</param>
    private static void LogOutcome(CheckSteps view, CheckRun run, bool cardFailed = false)
    {
        foreach (string note in run.Notes)
        {
            view.Log($"Note: {note}");
        }

        // WHY: the results only count the graphics package's other devices; the names belong somewhere the user can read.
        foreach (var gpu in run.Gpus)
        {
            view.Log($"Left out, graphics card (see the Graphics card tab): {gpu.Device.DisplayName}");
        }

        if (run.GpuComponents.Count > 0)
        {
            view.Log($"Left out, part of a graphics card's driver package: {string.Join(", ", run.GpuComponents.Select(d => d.DisplayName))}");
        }

        LogSummary(view, run, run.Results, cardFailed);
    }

    /// <param name="listed">The devices whose update or error gets a line: all of them after a check, only the ones a
    /// background catalog round looked up after that round (the others are in the log already).</param>
    private static void LogSummary(CheckSteps view, CheckRun run, IEnumerable<DeviceResult> listed, bool cardFailed)
    {
        int Count(DeviceStatus status) => run.Results.Count(r => r.Status == status);
        int notChecked = run.Results.Count(r => r.CatalogPending);

        // WHY each one: a bug report about a wrong or missing offer needs the versions and the source.
        foreach (var result in listed)
        {
            if (result.Status == DeviceStatus.UpdateAvailable && result.Check?.Best is not null)
            {
                view.Log($"Update: {LogLines.Planned(result.Check!)}");
            }
            else if (result.Error is { } error)
            {
                view.Log($"Failed: {result.Device.DisplayName}: {error}");
            }
        }

        string summary = $"{run.Results.Count} devices, {Count(DeviceStatus.UpdateAvailable)} with an update, {Count(DeviceStatus.UpToDate)} up to date, "
            + $"{Count(DeviceStatus.NotFound)} with no update offered, {Count(DeviceStatus.Error)} failed"
            + (notChecked > 0 ? $", {notChecked} not checked in the Microsoft Update Catalog yet" : "");
        view.Log($"Done: {summary}");

        // WHY not "succeeded" for a failed source or device: the user then looks for the reason in this log.
        view.Save(run.Offline ? LogResult.Failed : run.Failures.Count > 0 || cardFailed || Count(DeviceStatus.Error) > 0 ? LogResult.Partly : LogResult.Succeeded, summary);
    }

    /// <summary>
    /// Shows the log of the check whose results are on screen: on the Logs tab once it is saved (the background
    /// catalog rounds save it again), otherwise in a dialog with a button that copies it.
    /// </summary>
    private async void OnCheckDetailsClick(object sender, RoutedEventArgs e)
    {
        if (_results is not { } results || Dialogs.AnyOpen)
        {
            return;
        }

        if (results.Log.RunLog.Path is { } path)
        {
            // WHY saved first: a background catalog round adds lines between its saves; the file must have them all.
            results.Log.SaveAgain();
            LogsLink.Show(path);
            return;
        }

        string text = results.Log.LogText;
        var content = new ScrollViewer
        {
            MaxHeight = 420,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            Content = new TextBlock { Text = text, IsTextSelectionEnabled = true, FontFamily = new FontFamily("Consolas"), FontSize = 12 },
        };
        var dialog = Dialogs.Create(XamlRoot, Strings.Get("Details_Title"), content, primary: Strings.Get("Details_Copy"), secondary: null, close: Strings.Get("Dialog_Close"));
        if (await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary)
        {
            Copy(text);
        }
    }

    private void ShowCancelling()
    {
        CancelCheckButton.IsEnabled = CancelCheckButton2.IsEnabled = false;
        CheckNow.Text = CheckLogLine.Text = Strings.Get("Check_Cancelling");
    }

    /// <summary>The device that was looked up last.</summary>
    private string _lastChecked = "";

    /// <summary>
    /// The ring and the line under it. The ring is as full as the main step really is. WHY it stays full while another step
    /// still runs: that one can't be measured, so the line says what is waited for, and for how long.
    /// </summary>
    private void ShowRing()
    {
        if (_steps is not { } view)
        {
            return;
        }

        var main = view.Main;
        var measured = main?.Measured;
        var waiting = view.Items.Where(s => s.State == StepState.Running && s != main).ToList();
        CheckRing.IsIndeterminate = main is null;
        (CheckRing.Value, CheckRing.Maximum) = measured is var (value, maximum) ? (value, maximum) : (0, 1);
        CheckCount.Text = measured is null ? "" : measured.Value.Value.ToString("0", CultureInfo.CurrentCulture);
        CheckTotal.Text = measured is null ? "" : Strings.Format(main!.Unit, measured.Value.Maximum.ToString("0", CultureInfo.CurrentCulture));
        if (!CancelCheckButton.IsEnabled)
        {
            // "Cancelling..." stays until the check has ended.
            return;
        }

        CheckNow.Text = main is { State: StepState.Running } ? _lastChecked
            : waiting is [.., var last] ? Strings.Format(main is { State: not StepState.Waiting } ? "Check_StillWaiting" : "Check_Step", last.Title, CheckSteps.TimeText(last))
            : "";
        CheckLogLine.Text = string.Join(". ", new[] { measured is null ? "" : $"{CheckCount.Text} {CheckTotal.Text}", CheckNow.Text }.Where(t => t.Length > 0));
        AutomationProperties.SetName(CheckRing, CheckLogLine.Text);
    }

    private void OnShowCheckLogClick(object sender, RoutedEventArgs e)
    {
        ShowCheckLog(true);
        FocusOn(HideCheckLogButton);
    }

    private void OnHideCheckLogClick(object sender, RoutedEventArgs e)
    {
        ShowCheckLog(false);
        FocusOn(ShowCheckLogButton);
    }

    private void ShowCheckLog(bool show)
    {
        CheckRingView.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        CheckLogView.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            CheckLog.Open();
        }
        else
        {
            CheckLog.Close();
        }
    }

    /// <summary>WHY the ring gives way: title, steps and buttons need about 330 pixels, and "Cancel" should be seen without scrolling.</summary>
    private void OnCheckingSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double size = Math.Clamp(e.NewSize.Height - 370, 132, 212);
        CheckRingBox.Width = CheckRingBox.Height = size;
        bool small = size < 180;
        (CheckCount.FontSize, CheckCount.LineHeight, CheckTotal.FontSize) = small ? (32, 36, 11) : (52, 56, 14);
    }

    private void OnCheckEvent(ScanSteps s, CheckEvent e)
    {
        switch (e)
        {
            case WindowsUpdateStarted w:
                // WHY the time: its search can't be measured, and it takes most of a scan.
                s.WindowsUpdate.TimedDetail = time => Strings.Format("Step_WindowsUpdateRunning", time);
                s.View.Start(s.WindowsUpdate);
                s.View.Log($"Windows Update: searching for drivers for {w.DeviceCount} devices");
                break;
            case WindowsUpdateFinished w:
                CheckSteps.Answered(s.WindowsUpdate);
                s.View.Log($"Windows Update: offers for {w.Offers} devices");
                break;
            case WindowsUpdateFailed f:
                CheckSteps.Fail(s.WindowsUpdate, f.Problem);
                s.View.Log($"Windows Update failed: {f.Message}");
                break;
            case OemCatalogStarted o:
                s.Oem = new CheckStep { Title = Strings.Format("Step_OemCatalog", o.Source), LogName = $"{o.Source} catalog", What = Strings.Get("Step_OemCatalog_What") };
                s.View.Items.Insert(s.View.Items.IndexOf(s.Catalog), s.Oem);
                s.View.Start(s.Oem);
                s.View.Log($"{o.Source}: reading the driver catalog for this PC model");
                break;
            case OemCatalogFinished o when s.Oem is { } oem:
                CheckSteps.Done(oem, o.Model ?? Strings.Get("Step_OemNoCatalog"));
                s.View.Log(o.Model is null ? $"{o.Source}: no catalog for this PC model" : $"{o.Source}: catalog for {o.Model}");
                break;
            case OemCatalogFailed f when s.Oem is { } oem:
                CheckSteps.Fail(oem, f.Problem);
                s.View.Log($"{f.Source} catalog failed: {f.Message}");
                break;
            case AmdChipsetStarted:
                s.Amd = CheckSteps.Step("Step_AmdChipset", "AMD chipset package");
                s.View.Items.Insert(s.View.Items.IndexOf(s.Catalog), s.Amd);
                s.View.Start(s.Amd);
                s.View.Log("AMD chipset package: reading AMD's support page");
                break;
            case AmdChipsetDownloadProgressed { Progress: { TotalBytes: > 0 and { } total } p } when s.Amd is { } amd:
                amd.Detail = Strings.Format("Step_AmdChipsetDownload", p.Bytes >> 20, total >> 20);
                break;
            case AmdChipsetUnpacking when s.Amd is { } amd:
                amd.Detail = Strings.Get("Step_AmdChipsetUnpacking");
                s.View.Log("AMD chipset package: downloaded, verifying and unpacking");
                break;
            case AmdChipsetFinished f when s.Amd is { } amd:
                CheckSteps.Done(amd, Strings.Format("Step_AmdChipsetDone", f.Revision, f.Offers));
                s.View.Log($"AMD chipset package {f.Revision}: an update for {f.Offers} devices");
                break;
            case AmdChipsetFailed f when s.Amd is { } amd:
                CheckSteps.Fail(amd, f.Problem);
                s.View.Log($"AMD chipset package failed: {f.Message}");
                break;
            case CatalogStarted c:
                s.View.Start(s.Catalog);
                s.Catalog.Progress(0, c.DeviceCount);
                s.View.Log($"Microsoft Update Catalog: looking up {c.DeviceCount} devices");
                break;
            case CatalogProgressed p:
                s.Catalog.Progress(p.Done, p.Total);
                s.Catalog.Detail = Strings.Format("Step_CatalogProgress", p.Done, p.Total);

                // WHY "checked" and not "now": several are looked up at the same time, and this one has just been answered.
                _lastChecked = Strings.Format("Check_Last", p.DeviceName);
                s.View.Log($"[{p.Done}/{p.Total}] {p.DeviceName}");
                break;
            case CatalogFinished f:
                if (f.Failure is { } failure)
                {
                    // WHY not done: a green tick next to devices nobody could ask about would be a lie.
                    if (f.Checked == 0)
                    {
                        CheckSteps.Fail(s.Catalog, failure.Problem);
                    }
                    else
                    {
                        CheckSteps.Partly(s.Catalog, Strings.Format("Step_CatalogFailed", f.Checked, failure.Devices + f.NotChecked, SourceText.Short(failure.Problem)));
                    }
                }
                else if (f.NotChecked == 0)
                {
                    CheckSteps.Done(s.Catalog, Strings.Format("Step_CatalogDone", f.Checked));
                }
                else
                {
                    CheckSteps.Partly(s.Catalog, Strings.Format("Step_CatalogPartly", f.Checked, f.NotChecked));
                }

                break;
        }

        ShowRing();
    }

    private void OnAcerPackEvent(AcerSteps s, AcerPackEvent e)
    {
        switch (e)
        {
            case AcerPackDownloadProgressed { Progress: { TotalBytes: > 0 and { } total } p }:
                s.Download.Progress(p.Bytes >> 20, total >> 20);
                s.Download.Detail = Strings.Format("Step_AcerDownloadDetail", p.Bytes >> 20, total >> 20);
                break;
            case AcerPackReading:
                s.View.Run(s.Read);
                s.View.Log("Acer: reading the INF files in the pack");
                break;
            case AcerPackUnpacking:
                s.View.Run(s.Unpack);
                s.View.Log("Acer: unpacking the folders of the drivers that are newer");
                break;
        }

        ShowRing();
    }
}
