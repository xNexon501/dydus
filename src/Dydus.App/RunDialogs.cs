using Dydus.Core.History;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>What happens after an update run that the user may not be there for.</summary>
internal enum AfterRun
{
    Nothing,

    /// <summary>Only when a driver needs it.</summary>
    Restart,

    /// <summary>Always, also when no driver needs a restart. Not after a run that was stopped.</summary>
    ShutDown,
}

/// <summary>Questions an update run asks, the same on the Drivers and the Graphics card tab.</summary>
internal static class RunDialogs
{
    private const int RestartCountdownSeconds = 60;

    /// <summary>
    /// Called by the engine from a worker thread when System Restore is off: shows the question on
    /// <paramref name="page"/>'s UI thread. <paramref name="showStatus"/> puts the short status next to the run.
    /// <paramref name="removal"/>: the run removes driver packages instead of installing drivers, so the question
    /// must not promise a backup (removed packages have none).
    /// </summary>
    public static Task<RestorePointChoice> AskRestoreOffAsync(FrameworkElement page, Action<string> showStatus, bool byPolicy, CancellationToken ct, bool removal = false)
    {
        var queue = page.DispatcherQueue;
        var answer = new TaskCompletionSource<RestorePointChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool queued = queue.TryEnqueue(async () =>
        {
            try
            {
                showStatus(Strings.Get(byPolicy ? "RestorePoint_OffByPolicy" : "RestorePoint_Off"));

                // WHY wait: the "close while installing" question may be open, and a second dialog can't open.
                // Its "Stop and close" cancels the run, and then there is nothing to ask.
                await Dialogs.WaitUntilNoneOpenAsync();
                if (ct.IsCancellationRequested)
                {
                    answer.TrySetCanceled(ct);
                    return;
                }

                var dialog = Dialogs.Create(
                    page.XamlRoot,
                    Strings.Get("RestoreOff_Title"),
                    Dialogs.Text(Strings.Get((byPolicy, removal) switch
                    {
                        (true, false) => "RestoreOff_PolicyBody",
                        (false, false) => "RestoreOff_Body",
                        (true, true) => "RestoreOff_CleanupPolicyBody",
                        (false, true) => "RestoreOff_CleanupBody",
                    })),
                    primary: byPolicy ? null : Strings.Get("RestoreOff_TurnOn"),
                    secondary: Strings.Get("RestoreOff_Without"),
                    close: Strings.Get("Dialog_Cancel"));
                dialog.DefaultButton = byPolicy ? ContentDialogButton.Close : ContentDialogButton.Primary;

                // WHY: the run may end (Stop clicked) while the question is open; the dialog must not stay.
                // WHY the Opened check: Hide() is ignored while the dialog is still opening (seen live), so a cancel
                // that comes before Opened closes it from there.
                bool opened = false;
                dialog.Opened += (_, _) =>
                {
                    opened = true;
                    if (ct.IsCancellationRequested)
                    {
                        dialog.Hide();
                    }
                };
                using var registration = ct.Register(() => queue.TryEnqueue(() =>
                {
                    if (opened)
                    {
                        dialog.Hide();
                    }
                }));
                var result = await Dialogs.ShowAsync(dialog);
                if (ct.IsCancellationRequested)
                {
                    answer.TrySetCanceled(ct);
                    return;
                }

                answer.TrySetResult(result switch
                {
                    ContentDialogResult.Primary => RestorePointChoice.TurnOn,
                    ContentDialogResult.Secondary => RestorePointChoice.ContinueWithout,
                    _ => RestorePointChoice.Cancel,
                });
            }
            catch (Exception ex)
            {
                // WHY catch all: an exception escaping this callback would end the app; the run gets it instead.
                answer.TrySetException(ex);
            }
        });
        if (!queued)
        {
            answer.TrySetResult(RestorePointChoice.Cancel);
        }

        return answer.Task;
    }

    /// <summary>
    /// The choice of what happens after the run. WHY it starts with "nothing" each time: a shutdown that was wanted once must not
    /// surprise anybody the next time.
    /// </summary>
    public static (FrameworkElement View, Func<AfterRun> Chosen) AfterRunChoice()
    {
        AfterRun[] all = [AfterRun.Nothing, AfterRun.Restart, AfterRun.ShutDown];
        var list = new SteadyComboBox
        {
            Style = (Style)Application.Current.Resources["DefaultComboBoxStyle"],
            MinWidth = 240,
            IsTextSearchEnabled = false,
            VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = all.Select(a => Strings.Get($"Confirm_After_{a}")).ToList(),
            SelectedIndex = 0,
        };
        AutomationProperties.SetName(list, Strings.Get("Confirm_After"));
        var label = Dialogs.Text(Strings.Get("Confirm_After"));
        label.VerticalAlignment = VerticalAlignment.Center;
        return (new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { label, list } }, () => all[Math.Max(0, list.SelectedIndex)]);
    }

    /// <summary>Whether the run's end calls for what the user chose.</summary>
    public static bool IsDue(AfterRun after, UpdateOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return !Activity.CloseWhenDone && after switch
        {
            AfterRun.Restart => outcome.RebootRequired,

            // WHY not after a stopped run: whoever stopped it is at the PC.
            AfterRun.ShutDown => outcome.Stop == UpdateStop.Completed,
            _ => false,
        };
    }

    /// <summary>
    /// Never restarts or shuts down without a visible countdown the user can cancel. The countdown waits until a question that is
    /// open (on another tab) is answered and whatever else runs has ended (a driver backup, another install): the user
    /// chose it and may have walked away, so it must not be dropped.
    /// </summary>
    public static async Task CountdownAsync(FrameworkElement page, AfterRun after, Action<Fault> showError)
    {
        string texts = after == AfterRun.ShutDown ? "ShutDown" : "Restart";
        do
        {
            while (Dialogs.AnyOpen || !Activity.CanExit)
            {
                await Task.Delay(200);
            }

            // WHY not before a shutdown: nothing goes on by itself after it.
            if (after == AfterRun.Restart && !Activity.CloseWhenDone && !await WaitForWindowsUpdateAsync(page))
            {
                return;
            }
        }
        while (Dialogs.AnyOpen || !Activity.CanExit);

        if (Activity.CloseWhenDone)
        {
            return;
        }

        int left = RestartCountdownSeconds;
        var text = Dialogs.Text(Strings.Format($"{texts}_Countdown", left));
        var dialog = Dialogs.Create(page.XamlRoot, Strings.Get($"{texts}_Title"), text, primary: Strings.Get($"{texts}_Now"), secondary: null, close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Close;
        bool expired = false;
        var timer = page.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) =>
        {
            left--;
            text.Text = Strings.Format($"{texts}_Countdown", left);
            if (left <= 0)
            {
                expired = true;
                timer.Stop();
                dialog.Hide();
            }
        };
        timer.Start();
        var result = await Dialogs.ShowAsync(dialog);
        timer.Stop();
        if (result == ContentDialogResult.Primary || expired)
        {
            End(texts, after == AfterRun.ShutDown ? EngineCalls.Current.ShutDown : EngineCalls.Current.Restart, showError);
        }
    }

    /// <summary>
    /// Restarts Windows now, unless a driver install, rollback or device fix is running: in this window (another tab)
    /// or in another DYDUŚ process (the CLI), which holds the run lock. WHY here and not at each button: every
    /// restart button and the countdown come through here, and a restart in the middle of an install can leave a
    /// device half updated.
    /// </summary>
    public static async void Restart(FrameworkElement page, Action<Fault> showError)
    {
        // WHY only one at a time: Windows would be asked twice, and its refusal of the second would cancel what goes on after the first.
        if (_restarting)
        {
            return;
        }

        _restarting = true;
        try
        {
            if (await WaitForWindowsUpdateAsync(page))
            {
                End("Restart", EngineCalls.Current.Restart, showError);
            }
        }
        finally
        {
            _restarting = false;
        }
    }

    private static bool _restarting;

    /// <summary>No install, rollback or device fix is running, here or in another DYDUŚ process.</summary>
    private static bool CanEnd => Activity.CanExit && RunLockFree();

    /// <summary>
    /// Keeps a restart back until Windows Update has answered a check whose results are shown already. WHY: DYDUŚ goes on after the
    /// restart only with what it knows before it.
    /// </summary>
    /// <returns>False when the user no longer wants the restart.</returns>
    private static async Task<bool> WaitForWindowsUpdateAsync(FrameworkElement page)
    {
        // WHY again and again: a new check can take the place of the one waited for, and wait for Windows Update itself.
        while (Activity.WindowsUpdateAnswer is { IsCompleted: false } answer)
        {
            // WHY a moment first: an answer that came during a run is only being written down, and a dialog would flash up.
            if (await Task.WhenAny(answer, Task.Delay(300)) == answer)
            {
                continue;
            }

            await Dialogs.WaitUntilNoneOpenAsync();
            if (!CanEnd)
            {
                // WHY no wait: the answer is kept back until the install has ended, and the PC would restart the moment it does. The
                // caller says that something is running, or waits for that.
                return true;
            }

            var dialog = Dialogs.Create(page.XamlRoot, Strings.Get("Restart_Title"), Dialogs.Text(Strings.Get("Restart_WaitingForWindowsUpdate")), primary: null, secondary: null, close: Strings.Get("Dialog_Cancel"));
            bool closed = false;
            bool answered = false;

            // WHY from here: Hide() is ignored while the dialog is still opening.
            dialog.Opened += async (_, _) =>
            {
                await answer;
                if (!closed)
                {
                    answered = true;
                    dialog.Hide();
                }
            };
            await Dialogs.ShowAsync(dialog);
            closed = true;
            if (!answered)
            {
                return false;
            }
        }

        return true;
    }

    /// <param name="texts">Whose error texts: "Restart" or "ShutDown".</param>
    private static void End(string texts, Func<string?> end, Action<Fault> showError)
    {
        if (!CanEnd)
        {
            showError(new Fault(Strings.Get($"Error_{texts}Busy")));
        }
        else if (end() is { } error)
        {
            showError(error == SystemRestart.OthersSignedIn ? new Fault(Strings.Get("Error_OthersSignedIn")) : new Fault(Strings.Get($"Error_{texts}"), "", error));
        }
    }

    /// <summary>Whether no run holds the lock (taken and released at once). A lock that can't be checked counts as held.</summary>
    private static bool RunLockFree()
    {
        try
        {
            using var runLock = EngineCalls.Current.TakeRunLock();
            return runLock is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>Status texts of an update run, the same on the Drivers and the Graphics card tab.</summary>
internal static class RunText
{
    /// <summary>
    /// The restore point line for <paramref name="e"/>, or null when it isn't about the restore point.
    /// <paramref name="settled"/> is true once the run has a restore point or goes on without one.
    /// </summary>
    public static string? RestorePoint(UpdateEvent e, out bool settled)
    {
        settled = e is RestorePointReady or RestorePointReused or RestorePointSkipped;
        return e switch
        {
            RestorePointStarted => Strings.Get("RestorePoint_Creating"),

            // The question itself comes once the first package has passed verification.
            RestorePointOff off => Strings.Get(off.ByPolicy ? "RestorePoint_OffByPolicy" : "RestorePoint_Off"),
            RestorePointTurningOn => Strings.Get("RestorePoint_TurningOn"),
            RestorePointReady r => Strings.Format("RestorePoint_Created", When(r.Point.CreationTime ?? DateTimeOffset.Now)),
            RestorePointReused u => u.Point.CreationTime is { } time
                ? Strings.Format("RestorePoint_Reused", When(time))
                : Strings.Get("RestorePoint_ReusedNoTime"),
            RestorePointSkipped => Strings.Get("RestorePoint_Skipped"),
            _ => null,
        };
    }

    private static string When(DateTimeOffset time) => time.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>How often a run's numbers are shown again. WHY not once a second: a tick that comes a little late skips one.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(500);

    /// <summary>Minutes and seconds, e.g. <c>3:05</c>.</summary>
    public static string Time(TimeSpan time) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(int)time.TotalMinutes}:{time.Seconds:00}");

    /// <summary>What a run is doing, or what holds it up.</summary>
    /// <param name="nameOf">The name in a row of the run.</param>
    /// <param name="downloads">False when the packages come from a folder or an unpacked driver pack.</param>
    public static string Status(RunNumbers now, Func<int, string> nameOf, bool downloads = true)
    {
        ArgumentNullException.ThrowIfNull(now);
        ArgumentNullException.ThrowIfNull(nameOf);
        return now.Phase switch
        {
            // WHY counted by what is done: the packages go in as they are ready, not from top to bottom.
            RunPhase.Installing => Strings.Format("Update_Installing", Math.Min(now.Done + 1, now.Count), now.Count, nameOf(now.Installing[0])),
            RunPhase.Options => Strings.Get("Update_Options"),
            RunPhase.App => Strings.Get("Update_AmdSoftware"),
            RunPhase.RestorePoint => Strings.Get("Update_WaitingForRestorePoint"),
            RunPhase.CatalogBusy => CatalogWait(now.CatalogWait),
            RunPhase.WaitingForDevices => Strings.Get("Update_WaitingForDevices"),
            RunPhase.LookingForMore => Strings.Get("Update_LookingForMore"),
            RunPhase.Ending => Strings.Get("Update_Finishing"),
            _ => Strings.Get(downloads ? "Update_Working" : "Update_Checking"),
        };
    }

    /// <summary>
    /// Until when an item waits for the Microsoft Update Catalog's request limit. WHY a clock time and not a live
    /// countdown: the wait is fixed when it starts, so the time it ends needs no timer. The 59 s round the minute up,
    /// so the time shown is never already past while the item still waits.
    /// </summary>
    public static string CatalogUntil(TimeSpan wait) => DateTime.Now.Add(wait).AddSeconds(59).ToString("t", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>The same as a sentence, for the line about the whole run.</summary>
    public static string CatalogWait(TimeSpan wait) => Strings.Format("Item_WaitingForCatalog", CatalogUntil(wait));

    /// <summary>The summary's headline: how many of the planned drivers are in.</summary>
    public static string Headline(UpdateOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        // WHY not the options of a graphics card: they are no drivers, and the headline counts drivers.
        var drivers = outcome.Entries.Where(e => e.Option is null).ToList();
        int total = drivers.Count;
        int installed = drivers.Count(e => e.Result is InstallResult.Installed or InstallResult.RebootRequired);
        string title = installed == 0 ? Strings.Get("Summary_Nothing")
            : installed == total ? Strings.Count("Summary_All", total)
            : Strings.Count("Summary_Some", total, installed);
        return outcome.Stop == UpdateStop.Cancelled ? Strings.Format("Summary_Stopped", title) : title;
    }

    /// <summary>The line under the headline: what is left to do. Empty for nothing.</summary>
    /// <param name="goesOn">After the restart DYDUŚ installs the rest by itself.</param>
    public static string NextStep(UpdateOutcome outcome, bool goesOn = false)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.Stop == UpdateStop.NoRestorePoint ? Strings.Get("Summary_NoRestorePointWhy")
            : outcome.RebootRequired ? Strings.Get(goesOn ? "Summary_RestartGoesOn" : "Summary_RestartHere")
            : "";
    }
}
