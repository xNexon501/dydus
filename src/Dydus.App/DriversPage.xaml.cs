using System.ComponentModel;
using System.Text.Json;
using Dydus.Core.Background;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Sources.Realtek;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>Start screen, then the scan and update check, then the results.</summary>
public sealed partial class DriversPage : Page
{
    private readonly DispatcherQueueTimer _quotaTimer;
    private CancellationTokenSource? _cancel;
    private List<ResultGroup> _groups = [];
    private CheckResults? _results;
    private bool _updatingSelection;

    /// <summary>Acer's driver pack the shown results come from; null for a normal check. Holds an unpacked folder.</summary>
    private AcerPackCheck? _acerPack;

    /// <summary>Completes when a running Acer pack check has ended and cleaned up; null when none runs.</summary>
    private TaskCompletionSource? _acerCheckDone;

    public DriversPage()
    {
        InitializeComponent();
        _quotaTimer = DispatcherQueue.CreateTimer();
        _quotaTimer.Interval = TimeSpan.FromSeconds(1);
        _quotaTimer.Tick += (_, _) => OnQuotaTick();
        if (!Program.ComSecurityReady)
        {
            WarningBar.Message = Strings.Get("Warning_ComSecurity");
            WarningBar.IsOpen = true;
        }

        if (AppConfig.LoadError is { } settingsError)
        {
            // WHY a warning: with the defaults, updates the user chose to ignore are listed and selected again.
            // WHY appended: both warnings matter, and the bar shows one message.
            string settingsWarning = Strings.Format("Warning_Settings", settingsError);
            WarningBar.Message = WarningBar.IsOpen ? WarningBar.Message + "\n" + settingsWarning : settingsWarning;
            WarningBar.IsOpen = true;
        }

        AppConfig.Changed += (_, _) =>
        {
            RebuildList();
            CloseAnsweredOffer();
        };
    }

    /// <summary>Raised on the UI thread after a scan and check finished, with the scanned devices.</summary>
    internal event EventHandler<IReadOnlyList<Device>>? ScanFinished;

    /// <summary>The user asked for the Graphics card tab.</summary>
    internal event EventHandler? OpenGpuTabRequested;

    /// <summary>What the last check found; the update plan is made from it.</summary>
    /// <param name="Log">The check's steps and details log, shown again by "Check details" on the results screen.</param>
    private sealed record CheckResults(HardwareDump Dump, TargetPlatform Platform, CheckRun Run, CheckSteps Log);

    private void OnScanClick(object sender, RoutedEventArgs e) => Scan(tickFound: false);

    /// <summary>A check is running on this tab (a scan, an Acer pack check, or waiting to take over the list).</summary>
    internal bool IsChecking => _cancel is not null || _acerCheckDone is not null || _stopping;

    /// <summary>
    /// "Install now" on a background check notification: the same check as "Scan my PC", with the notified updates
    /// ticked and the others not. Nothing is installed without the usual click and confirmation.
    /// </summary>
    internal void CheckFromNotification()
    {
        // WHY not with a checked Acer pack: a new check discards it (a 2 GB download); the user can scan again.
        if (!_updating && !IsChecking && _acerPack is null && _folder is null)
        {
            Scan(tickFound: true);
        }
    }

    /// <param name="tickFound">Tick the updates the last background check notified (see <see cref="FoundTicks"/>).</param>
    private async void Scan(bool tickFound)
    {
        if (!await TakeOverAsync())
        {
            return;
        }

        DiscardAcerPack();
        _folder = null;
        ErrorBar.IsOpen = false;
        ReportBar.IsOpen = false;
        var steps = ShowScanSteps();
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        try
        {
            steps.View.Run(steps.Scan);
            steps.View.Log("Scanning the hardware");

            // WHY Task.Run: the SetupAPI scan and the Windows Update search block; the window must stay responsive.
            var dump = await Task.Run(EngineCalls.Current.TakeDump, cancel.Token);
            CheckSteps.Done(steps.Scan, Strings.Format("Step_ScanDone", dump.Devices.Count));
            steps.View.Log($"{dump.Devices.Count} devices found");
            if (TargetPlatform.FromSystemInfo(dump.System) is not { } platform)
            {
                ShowError(Strings.Format("Error_Architecture", dump.System.Architecture));
                steps.View.Log($"Unsupported processor architecture: {dump.System.Architecture}");
                steps.View.Save(LogResult.Failed, $"unsupported processor architecture {dump.System.Architecture}");
                return;
            }

            var progress = new Progress<CheckEvent>(e => OnCheckEvent(steps, e));
            var log = LogTo(steps.View);
            var run = await Task.Run(
                () => EngineCalls.Current.Check(dump, platform, EngineCalls.Current.OpenHistory(out _)?.Current, progress, log, cancel.Token),
                cancel.Token);
            steps.View.Finish();
            LogOutcome(steps.View, run);
            IReadOnlyDictionary<string, bool>? ticks = null;
            if (tickFound)
            {
                (ticks, string line) = await Task.Run(() => FoundTicks(run));
                steps.View.Log(line);
                steps.View.SaveAgain();
            }

            ShowResults(dump, platform, run, steps.View, ticks);

            // WHY after the driver check, with its devices: one click on "Scan my PC" also checks the graphics cards
            // (their vendors' packages), and the result waits on the Graphics card tab.
            ScanFinished?.Invoke(this, dump.Devices);
        }
        catch (OperationCanceledException)
        {
            steps.View.Log("Check cancelled");
            steps.View.Save(LogResult.Cancelled, "cancelled");
            Show(StartPanel);
        }
        catch (Exception ex) when (ex is Win32Exception or PlatformNotSupportedException or UnauthorizedAccessException or IOException)
        {
            steps.View.Log($"Check failed: {ex.Message}");
            steps.View.Save(LogResult.Failed, ex.Message);
            ShowError(ex.Message);
        }
        finally
        {
            _cancel = null;
        }
    }

    private void OnGpuLinkClick(Microsoft.UI.Xaml.Documents.Hyperlink sender, Microsoft.UI.Xaml.Documents.HyperlinkClickEventArgs args) =>
        OpenGpuTabRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Downloads and checks Acer's driver pack for this model; its offers then replace the list. WHY only on request:
    /// the pack is about 2 GB, and Acer's catalog says nothing about the drivers in it.
    /// </summary>
    private async void OnCheckAcerPackClick(object sender, RoutedEventArgs e)
    {
        if (_results is not { Run.AcerPack: { } found } results)
        {
            return;
        }

        if (!await TakeOverAsync())
        {
            return;
        }

        ErrorBar.IsOpen = false;
        ReportBar.IsOpen = false;
        var steps = ShowAcerSteps();
        steps.View.Run(steps.Download);
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _acerCheckDone = done;
        try
        {
            var progress = new Progress<AcerPackEvent>(e => OnAcerPackEvent(steps, e));
            var log = LogTo(steps.View);
            var history = EngineCalls.Current.OpenHistory(out _)?.Current;
            var pack = await Task.Run(() => EngineCalls.Current.CheckAcerPack(found, results.Dump, results.Platform, history, progress, log, cancel.Token), cancel.Token);
            steps.View.Finish();
            LogOutcome(steps.View, pack.Run);
            DiscardAcerPack();
            _acerPack = pack;
            ShowResults(results.Dump, results.Platform, pack.Run, steps.View);
        }
        catch (OperationCanceledException)
        {
            // WHY in the shown check's log: its results stay on screen, so "Check details" shows that log. The pack
            // check's own lines (download, verification) are saved as a log of their own.
            results.Log.Log("Acer driver pack check cancelled");
            results.Log.SaveAgain();
            steps.View.Log("Acer driver pack check cancelled");
            steps.View.Save(LogResult.Cancelled, "Acer driver pack check cancelled");
            Show(ResultsPanel);
            ScheduleContinue(CatalogPendingCount(results.Run));
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void handler must not let one escape (download, MD5, unpacking, disk).
            ShowRunError(Strings.Format("Error_AcerPack", ex.Message));
            results.Log.Log($"Acer driver pack check failed: {ex.Message}");
            results.Log.SaveAgain();
            steps.View.Log($"Acer driver pack check failed: {ex.Message}");
            steps.View.Save(LogResult.Failed, $"Acer driver pack check failed: {ex.Message}");
            Show(ResultsPanel);
            ScheduleContinue(CatalogPendingCount(results.Run));
        }
        finally
        {
            _cancel = null;
            _acerCheckDone = null;
            done.SetResult();
        }
    }

    /// <summary>
    /// Stops a running Acer pack check; the task completes once it has deleted its download. Null when none runs.
    /// WHY the window waits for it: closed halfway, the partial 2 GB download would stay in the work folder.
    /// </summary>
    internal Task? StopAcerPackCheck()
    {
        if (_acerCheckDone is not { } done)
        {
            return null;
        }

        ShowCancelling();
        _cancel?.Cancel();
        return done.Task;
    }

    /// <summary>Deletes the unpacked Acer pack, if any (a new scan, after its update run, or when the window closes).</summary>
    internal void DiscardAcerPack()
    {
        if (_acerPack is not { } pack)
        {
            return;
        }

        _acerPack = null;
        pack.Dispose();
        if (pack.DeleteError is { } error)
        {
            ShowWarning(Strings.Format("Warning_WorkFolder", pack.WorkFolder, error));
        }
    }

    private void OnCancelCheckClick(object sender, RoutedEventArgs e)
    {
        ShowCancelling();
        _cancel?.Cancel();
    }

    /// <summary>
    /// Which offered rows to tick from the background check's found list (a file in the user's profile, read as the
    /// user). Null keeps the normal default ticks: nothing notified for drivers, or the file can't be read. WHY it can
    /// only tick: the file is writable by anything running as the user, and this app runs elevated.
    /// </summary>
    private static (IReadOnlyDictionary<string, bool>? Ticks, string LogLine) FoundTicks(CheckRun run)
    {
        NotificationState state;
        try
        {
            state = EngineCalls.Current.ReadNotifications();
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, $"The notified updates could not be read, the usual ones are selected: {ex.Message}");
        }

        var settings = AppConfig.Settings;
        var ticks = FoundSelection.Ticks(
            state.Found,
            run.Results.Select(r => (r.Device.InstanceId, ResultSections.Classify(r, settings) is { } section && ResultSections.SelectedByDefault(section, settings))));
        return (ticks, ticks is null
            ? "No driver updates were notified, the usual ones are selected"
            : $"Selected the updates from the notification: {ticks.Count(t => t.Value)}");
    }

    /// <param name="ticks">Instance ID to ticked for every row, or null for the default ticks.</param>
    private void ShowResults(HardwareDump dump, TargetPlatform platform, CheckRun run, CheckSteps log, IReadOnlyDictionary<string, bool>? ticks = null)
    {
        _results = new CheckResults(dump, platform, run, log);
        BuildList(keepSelection: ticks);

        if (run.WuaFailed)
        {
            WarningBar.Message = Strings.Get("Warning_WindowsUpdateFailed");
            WarningBar.IsOpen = true;
        }

        bool fromPack = _acerPack is not null && ReferenceEquals(_acerPack.Run, run);
        bool fromFolder = _folder is not null && ReferenceEquals(_folder.Run, run);

        // WHY no report of the Acer pack's or an offline folder's results: they compare the devices with the pack or
        // the folder only, so a driver Windows Update offers would show as "no update found". The report is of the
        // regular check.
        SaveReportButton.Visibility = fromPack || fromFolder ? Visibility.Collapsed : Visibility.Visible;
        ScheduleContinue(fromPack || fromFolder ? 0 : CatalogPendingCount(run));
        ShowFolderBar(fromFolder);

        // WHY only a count of the package's other devices in the line: their names made it six lines long on a small
        // window. The names are in the tooltip and the check's log.
        string gpus = string.Join(", ", run.Gpus.Select(g => g.Device.DisplayName));
        GpuText.Text = run.GpuComponents.Count > 0
            ? Strings.Format("Results_GpusLineWithParts", gpus, run.GpuComponents.Count)
            : Strings.Format("Results_GpusLine", gpus);
        GpuLinkText.Text = Strings.Get("Results_GpuLink");
        ToolTipService.SetToolTip(GpuLine, run.GpuComponents.Count > 0
            ? Strings.Format("Results_GpuComponents", string.Join(", ", run.GpuComponents.Select(d => d.DisplayName)))
            : null);
        // WHY hidden for an offline folder: the graphics tab checks the maker's site, which a PC without internet
        // can't reach. Shown for a driver backup: graphics drivers are not in it, and the line says where they are.
        GpuLine.Visibility = run.Gpus.Count > 0 && (!fromFolder || _folder!.ShowGraphics) ? Visibility.Visible : Visibility.Collapsed;

        if (run.AcerPack is { } acer)
        {
            string date = acer.Date.ToString("d", System.Globalization.CultureInfo.CurrentCulture);
            AcerBar.Message = Strings.Format(fromPack ? "Results_FromAcerPack" : "Results_AcerPack", acer.Model, date);
            CheckAcerPackButton.Visibility = fromPack ? Visibility.Collapsed : Visibility.Visible;
        }

        AcerBar.IsOpen = run.AcerPack is not null;

        RealtekBar.Message = string.Join(
            " ",
            run.RealtekLanNotes
                .Select(n => Strings.Format(
                    "Results_RealtekLan",
                    n.Device.DisplayName,
                    n.Release.PackageVersion,
                    n.Release.Date.ToString("d", System.Globalization.CultureInfo.CurrentCulture),
                    n.InstalledVersion))
                .Append(Strings.Format("Results_RealtekHow", string.Join(", ", run.RealtekLanNotes.Select(n => RealtekLanPage.RowName(n.Release.Family)).Distinct().Select(r => $"\"{r}\"")))));
        RealtekBar.IsOpen = run.RealtekLanNotes.Count > 0;

        UpdateSelection();
        Show(ResultsPanel);

        // WHY not after a folder: a weekly online check means nothing to a PC that may have no internet; the offer
        // comes after its first regular check.
        if (!fromFolder)
        {
            ShowBackgroundOffer();
        }
    }

    /// <summary>
    /// Fills the sections and the summary from the last check and the current settings. With
    /// <paramref name="keepSelection"/> (instance ID to ticked), rows that were listed before keep their tick.
    /// </summary>
    private void BuildList(IReadOnlyDictionary<string, bool>? keepSelection)
    {
        if (_results is not { } results)
        {
            return;
        }

        var run = results.Run;
        var settings = AppConfig.Settings;
        _groups = DeviceRow.Build(run, results.Dump.Devices, settings, keepSelection);
        foreach (var row in _groups.SelectMany(g => g.Rows))
        {
            row.SelectionChanged += (_, _) => UpdateSelection();
        }

        SectionsList.ItemsSource = _groups;

        int ignored = run.Results.Count(r => ResultSections.Classify(r, settings) == ResultSection.Ignored);
        int addons = run.Results.Count(r => r.Check is { MissingAddons.Count: > 0 } && ResultSections.Classify(r, settings) != ResultSection.Ignored);
        int updates = run.Results.Count(r => r.Status == DeviceStatus.UpdateAvailable) - ignored - addons;
        int upToDate = run.Results.Count(r => r.Status == DeviceStatus.UpToDate);
        int nothing = run.Results.Count(r => r.Status == DeviceStatus.NotFound);
        int failed = run.Results.Count(r => r.Status == DeviceStatus.Error);

        // WHY other words for a folder: only its drivers were compared, no official source was asked.
        bool fromFolder = _folder is not null && ReferenceEquals(_folder.Run, run);
        ResultsSummary.Text = updates switch
        {
            0 when addons > 0 => Strings.Format("Results_MissingAddons", addons),
            _ when addons > 0 => Strings.Format("Results_UpdatesAndAddons", updates, addons),
            0 => Strings.Get(fromFolder ? "Results_FolderNoUpdates" : "Results_NoUpdates"),
            1 => Strings.Get("Results_OneUpdate"),
            _ => Strings.Format("Results_Updates", updates),
        };
        ResultsDetail.Text = (fromFolder
                ? Strings.Format("Results_FolderDetail", run.Results.Count, upToDate)
                : Strings.Format("Results_Detail", run.Results.Count, upToDate, nothing))
            + (ignored > 0 ? " " + Strings.Format("Results_Ignored", ignored) : "")
            + (failed > 0 ? " " + Strings.Format("Results_Failed", failed) : "");
        UpdateSelection();
    }

    /// <summary>
    /// After a settings change: same check, new sections; ticks stay. Rows without a checkbox (ignored, shared ID)
    /// are not kept, so an update that stops being ignored starts out like a new one. Not during this tab's run (its
    /// list is fixed); a Graphics card run doesn't touch the list.
    /// </summary>
    private void RebuildList()
    {
        if (!_updating)
        {
            BuildList(Rows.Where(r => r.IsSelectable && r.Check is not null).ToDictionary(r => r.Check!.Device.InstanceId, r => r.IsSelected, StringComparer.OrdinalIgnoreCase));
        }
    }

    private void OnIgnoreDeviceClick(object sender, RoutedEventArgs e) => Ignore(sender, wholeDevice: true);

    private void OnIgnoreVersionClick(object sender, RoutedEventArgs e) => Ignore(sender, wholeDevice: false);

    private void Ignore(object sender, bool wholeDevice)
    {
        if ((sender as FrameworkElement)?.DataContext is not DeviceRow { Check: { Best: { } offer } check })
        {
            return;
        }

        var rule = new IgnoredUpdate(check.Device.InstanceId, check.Device.DisplayName, wholeDevice ? null : offer.Candidate.Version.ToString());
        SaveSettings(AppConfig.Settings.Ignore(rule));
    }

    private void OnStopIgnoringClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DeviceRow { IgnoreRule: { } rule })
        {
            SaveSettings(AppConfig.Settings.StopIgnoring(rule));
        }
    }

    private void SaveSettings(AppSettings next)
    {
        if (!AppConfig.TrySave(next, out string? error))
        {
            ShowRunError(Strings.Format("Error_SaveSettings", error ?? ""));
        }
    }

    private IEnumerable<DeviceRow> Rows => _groups.SelectMany(g => g.Rows);

    private void UpdateSelection()
    {
        if (_updatingSelection)
        {
            return;
        }

        var selected = Rows.Count(r => r.IsSelected);
        var defaults = Rows.Where(r => r.IsSelectable && ResultSections.SelectedByDefault(r.Section, AppConfig.Settings)).ToList();
        SelectionText.Text = Strings.Format("Results_Selected", selected);
        UpdateButton.IsEnabled = selected > 0;
        SelectAllBox.IsEnabled = defaults.Count > 0;
        SelectAllBox.IsChecked = defaults.Count > 0 && defaults.All(r => r.IsSelected);
    }

    /// <summary>
    /// "Select all" covers missing drivers and recommended updates. WHY not optional ones: storage controller
    /// drivers can stop Windows from booting, so they are ticked one by one unless the user chose otherwise in Settings.
    /// </summary>
    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        bool select = SelectAllBox.IsChecked == true;
        _updatingSelection = true;
        try
        {
            foreach (var row in Rows)
            {
                if (!select)
                {
                    row.IsSelected = false;
                }
                else if (ResultSections.SelectedByDefault(row.Section, AppConfig.Settings))
                {
                    row.IsSelected = true;
                }
            }
        }
        finally
        {
            _updatingSelection = false;
        }

        UpdateSelection();
    }

    private void OnCopyRealtekClick(object sender, RoutedEventArgs e)
    {
        if (ClipboardText.TryCopy(RealtekLanPage.PageUri.AbsoluteUri) is { } error)
        {
            ShowRunError(Strings.Format("Gpu_CopyFailed", error));
        }
    }

    private void ShowError(string message)
    {
        ErrorBar.Title = Strings.Get("Error_Title");
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
        Show(StartPanel);
    }

    private void Show(FrameworkElement panel)
    {
        if (panel != CheckingPanel)
        {
            // WHY: the shown check's log keeps growing on the results screen; the hidden check screen stops following it.
            CheckLog.Detach();
        }

        foreach (var p in (FrameworkElement[])[StartPanel, CheckingPanel, ResultsPanel, UpdatePanel])
        {
            p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
