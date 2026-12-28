using System.ComponentModel;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Sources;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>Start screen, then the scan and update check, then the results.</summary>
public sealed partial class DriversPage : Page
{
    private readonly DispatcherQueueTimer _continueTimer;

    /// <summary>What went wrong when the app started; stays shown until the user closes it.</summary>
    private readonly string _startWarning;

    private CancellationTokenSource? _cancel;

    /// <summary>Acer's driver pack the shown results come from; null for a normal check. Holds an unpacked folder.</summary>
    private AcerPackCheck? _acerPack;

    /// <summary>Completes when a running Acer pack check has ended and cleaned up; null when none runs.</summary>
    private TaskCompletionSource? _acerCheckDone;

    public DriversPage()
    {
        InitializeComponent();
        SectionsList.ItemsSource = _groups;
        _continueTimer = DispatcherQueue.CreateTimer();
        _continueTimer.Interval = TimeSpan.FromSeconds(1);
        _continueTimer.Tick += (_, _) => OnContinueTick();
        _stepTimer = DispatcherQueue.CreateTimer();
        _stepTimer.Interval = TimeSpan.FromSeconds(1);
        _stepTimer.Tick += (_, _) =>
        {
            _steps?.Tick();
            ShowRing();
        };
        _runTimer = DispatcherQueue.CreateTimer();
        _runTimer.Interval = RunText.Tick;
        _runTimer.Tick += (_, _) => ShowRun();

        // WHY joined: both warnings matter, and the bar shows one message. WHY a warning for the settings: with the
        // defaults, updates the user chose to ignore are listed and selected again.
        var warnings = new List<string>();
        if (!Program.ComSecurityReady)
        {
            warnings.Add(Strings.Get("Warning_ComSecurity"));
        }

        if (AppConfig.LoadError is { } settingsError)
        {
            warnings.Add($"{Strings.Get("Warning_Settings")} {Strings.Get("Warning_SettingsBody")} ({settingsError})");
        }

        _startWarning = string.Join('\n', warnings);
        if (_startWarning.Length > 0)
        {
            ShowWarning(_startWarning);
        }

        AppConfig.Changed += (_, _) =>
        {
            RebuildList();
            CloseAnsweredOffer();
        };
        WindowsUpdateList.Changed += (_, _) =>
        {
            foreach (var row in _groups.SelectMany(g => g.Rows).OfType<DriverRow>())
            {
                row.WindowsUpdateChanged();
            }
        };
    }

    /// <summary>The user asked for the Graphics card tab.</summary>
    internal event EventHandler? OpenGpuTabRequested;

    /// <summary>The user asked for "PC without internet" on the Tools tab.</summary>
    internal event EventHandler? OpenOfflineToolRequested;

    /// <summary>The user asked for "Old driver packages" on the Tools tab.</summary>
    internal event EventHandler? OpenCleanupRequested;

    /// <summary>The user asked for the setting that keeps Windows Update away from drivers.</summary>
    internal event EventHandler? OpenSettingsRequested;

    /// <summary>The user asked to put back the driver a history entry (by ID) replaced.</summary>
    internal event EventHandler<string>? RestoreRequested;

    /// <summary>
    /// The Graphics card tab: a scan checks the cards there, and their result is part of this tab's list. Null until the tab was
    /// opened or <see cref="MakeGraphics"/> was called.
    /// </summary>
    internal GpuPage? Graphics { get; set; }

    /// <summary>Gives the Graphics card tab, and makes it (<see cref="Graphics"/>) when it was not needed so far.</summary>
    internal Func<GpuPage> MakeGraphics { get; set; } = () => throw new InvalidOperationException("The window sets it.");

    private void OnScanClick(object sender, RoutedEventArgs e) => Scan(tickFound: false);

    /// <summary>A check is running on this tab (a scan, an Acer pack check, or waiting to take over the list).</summary>
    internal bool IsChecking => _cancel is not null || _acerCheckDone is not null || _stopping;

    /// <summary>
    /// "Show updates" on a background check notification: the same check as "Scan my PC", with the notified updates
    /// ticked and the others not. Nothing is installed without the usual click and confirmation.
    /// </summary>
    internal void CheckFromNotification()
    {
        // WHY not over an Acer pack or a folder the user has not installed from yet: they opened it on purpose, and the
        // pack is a 2 GB download; the user can scan again.
        if (!_updating && !IsChecking && (_results is null or { Source: ResultSource.Scan } or { AfterRun: true }))
        {
            Scan(tickFound: true);
        }
    }

    /// <param name="tickFound">
    /// Tick the updates the last background check notified (see <see cref="FoundTicks"/>). WHY it then waits for Windows Update: they are
    /// ticked once, and some may come from there.
    /// </param>
    private async void Scan(bool tickFound) => await ScanAsync(tickFound, waitForAll: tickFound);

    /// <param name="waitForAll">Shows the results only when Windows Update has answered too, for what goes on from them by itself.</param>
    /// <returns>The scan ended and its results are shown.</returns>
    private async Task<bool> ScanAsync(bool tickFound, bool waitForAll)
    {
        if (!await TakeOverAsync())
        {
            return false;
        }

        CloseOldMessages();
        var steps = ShowScanSteps();
        FindNewRelease(steps.View);
        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        Task<bool>? cardCheck = null;
        Task<CheckRun>? check = null;
        bool handedOver = false;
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
                ShowError(new Fault(Strings.Format("Error_Architecture", dump.System.Architecture)));
                steps.View.Log($"Unsupported processor architecture: {dump.System.Architecture}");
                steps.View.Save(LogResult.Failed, $"unsupported processor architecture {dump.System.Architecture}");
                return false;
            }

            var progress = new Progress<CheckEvent>(e => OnCheckEvent(steps, e));
            var log = LogTo(steps.View);
            var history = await Task.Run(() => EngineCalls.Current.OpenHistory(out _)?.Current, cancel.Token);
            Activity.ReadRestartDue(history);
            if (GpuDevices.Find(dump.Devices) is { Count: > 0 } cards)
            {
                // WHY part of the scan: the results say whether the card waits for a driver. It is asked about at the same
                // time as everything else, so it takes no time of its own.
                steps.View.Start(steps.Graphics, Strings.Format("Step_GraphicsRunning", string.Join(", ", cards.Select(g => GpuRow.VendorName(g.Vendor)).Distinct())));
                steps.View.Log("Graphics cards: checking the makers' packages");
                cardCheck = CheckCardsAsync(MakeGraphics(), dump.Devices, steps, cancel.Token);
            }

            var early = new TaskCompletionSource<CheckRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            var whole = check = Task.Run(() => EngineCalls.Current.Check(dump, platform, history, waitForAll ? null : early.SetResult, progress, log, cancel.Token), cancel.Token);
            if (await Task.WhenAny(whole, early.Task) == whole)
            {
                // Throws what stopped it.
                await whole;
            }

            bool cardFailed = cardCheck is not null && !await cardCheck;
            cancel.Token.ThrowIfCancellationRequested();

            // WHY looked at only now: the card's maker can take longer than Windows Update.
            bool waits = !whole.IsCompleted;
            var run = waits ? await early.Task : await whole;
            if (run.Offline && cardCheck is not null)
            {
                if (Graphics!.HeardFromMaker)
                {
                    // Something blocks Microsoft's servers (a DNS filter), but there is internet.
                    run = run with { Offline = false, InternetWorks = true };
                }
                else
                {
                    // The card's maker could not answer either, and the results say so for the whole PC.
                    Graphics.ForgetFailedCheck();
                    cardFailed = false;
                }
            }

            if (waits)
            {
                steps.View.Log("The results are shown, Windows Update is still searching");
                steps.View.Save(LogResult.Partly, "Windows Update has not answered yet");
            }
            else
            {
                steps.View.Finish();
                LogOutcome(steps.View, run, cardFailed);
            }

            IReadOnlyDictionary<string, bool>? ticks = null;
            if (tickFound)
            {
                List<GpuCheck> waiting = [.. Graphics?.Checks?.Where(c => c.HasUpdate) ?? []];
                (ticks, string line) = await Task.Run(() => FoundTicks(run, waiting, history));
                steps.View.Log(line);
                steps.View.SaveAgain();
            }

            // WHY only now: until then Cancel goes back to the earlier results, which may be the pack's or a folder's.
            DiscardAcerPack();
            _folder = null;
            WindowsUpdateList.Show(run);
            var results = new CheckResults(dump, platform, run, steps.View, ResultSource.Scan, DateTimeOffset.Now) { History = history, CardFailed = cardFailed, WaitsForWindowsUpdate = waits };
            ShowResults(results, ticks);
            if (waits)
            {
                handedOver = true;
                WaitForWindowsUpdate(results, whole, cancel);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            steps.View.Log("Check cancelled");
            steps.View.Save(LogResult.Cancelled, "cancelled");
            ShowLastResults();
        }
        catch (Exception ex) when (ex is Win32Exception or PlatformNotSupportedException or UnauthorizedAccessException or IOException)
        {
            steps.View.Log($"Check failed: {ex.Message}");
            steps.View.Save(LogResult.Failed, ex.Message);
            ShowError(Fault.Of("Fault_CheckStopped", ex));
        }
        catch (Exception ex)
        {
            // WHY every other one too: a check changes nothing on the PC, so an error nobody thought of is a reason to say so, not to
            // close the app. The log gets the whole of it for a bug report.
            steps.View.Log($"Check failed with an unexpected error: {ex}");
            steps.View.Save(LogResult.Failed, ex.Message);
            ShowError(Fault.Of("Fault_CheckStopped", ex));
        }
        finally
        {
            if (cardCheck is { IsCompleted: false })
            {
                // The drivers' check ended early; the card's must not go on behind the next one.
                await cancel.CancelAsync();
                await cardCheck;
            }

            if (!handedOver)
            {
                if (check is not null)
                {
                    // Cancelled after its early results came; that it was stopped is no news.
                    await cancel.CancelAsync();
                    await ((Task)check).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
                }

                cancel.Dispose();
            }

            _cancel = null;
            _stepTimer.Stop();
        }

        return false;
    }

    /// <summary>The Graphics card tab's check as a step of the scan. False when a card could not be checked. Never throws.</summary>
    private static async Task<bool> CheckCardsAsync(GpuPage graphics, IReadOnlyList<Device> devices, ScanSteps steps, CancellationToken ct)
    {
        bool complete = await graphics.CheckFromScanAsync(devices, steps.View.RunLog, ct);
        if (complete)
        {
            CheckSteps.Done(steps.Graphics, Strings.Get("Step_GraphicsDone"));
        }
        else
        {
            CheckSteps.Fail(steps.Graphics, graphics.Checks?.Select(c => c.Failure?.Problem).FirstOrDefault(p => p is not null) ?? SourceProblem.Own);
        }

        return complete;
    }

    /// <summary>
    /// Downloads and checks Acer's driver pack for this model; its offers then replace the list. WHY only on request:
    /// the pack is about 2 GB, and Acer's catalog says nothing about the drivers in it.
    /// </summary>
    private async void CheckAcerPack()
    {
        if (_results is not { Run.AcerPack: { } found } results)
        {
            return;
        }

        if (!await TakeOverAsync())
        {
            return;
        }

        CloseOldMessages();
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
            ShowResults(new CheckResults(results.Dump, results.Platform, pack.Run, steps.View, ResultSource.AcerPack, DateTimeOffset.Now));
        }
        catch (OperationCanceledException)
        {
            // WHY in the shown check's log: its results stay on screen, so "Show how it was checked" shows that log. The
            // pack check's own lines (download, verification) are saved as a log of their own.
            results.Log.Log("Acer driver pack check cancelled");
            results.Log.SaveAgain();
            steps.View.Log("Acer driver pack check cancelled");
            steps.View.Save(LogResult.Cancelled, "Acer driver pack check cancelled");
            ShowLastResults();
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void handler must not let one escape (download, MD5, unpacking, disk).
            ShowRunError(Fault.Of("Error_AcerPack", ex));
            results.Log.Log($"Acer driver pack check failed: {ex.Message}");
            results.Log.SaveAgain();
            steps.View.Log($"Acer driver pack check failed: {ex.Message}");
            steps.View.Save(LogResult.Failed, $"Acer driver pack check failed: {ex.Message}");
            ShowLastResults();
        }
        finally
        {
            _cancel = null;
            _stepTimer.Stop();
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

    /// <summary>Deletes the unpacked Acer pack, if any (after new results, or when the window closes).</summary>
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

    /// <summary>Before something new starts: what an earlier check or run had to say is out of date now.</summary>
    private void CloseOldMessages()
    {
        ErrorBar.IsOpen = false;
        ReportBar.IsOpen = false;
        AppUpdatedBar.IsOpen = false;
        if (WarningBar.IsOpen)
        {
            WarningBar.Message = _startWarning;
            WarningBar.IsOpen = _startWarning.Length > 0;
        }
    }

    private void ShowError(Fault fault)
    {
        ShowRunError(fault);
        ShowLastResults();
    }

    private void Show(FrameworkElement panel)
    {
        if (panel != CheckingPanel)
        {
            // WHY: the shown check's log keeps growing on the results screen; the hidden check screen stops following it.
            CheckLog.Detach();
        }

        foreach (var p in (FrameworkElement[])[StartPanel, RestartedPanel, CheckingPanel, ResultsPanel, UpdatePanel])
        {
            p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>
    /// Puts the keyboard focus on a new screen's main button. WHY: the control that had it is hidden with the old screen,
    /// and the focus would fall back to the window's title bar.
    /// </summary>
    private void FocusOn(Control control) => ScreenFocus.Move(this, control);
}
