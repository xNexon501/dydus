using Dydus.Core.History;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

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
    /// Never restarts without a visible countdown the user can cancel. The countdown waits until a question that is open
    /// (on another tab) is answered and whatever else runs has ended (a driver backup, another install): the user
    /// ticked the restart and may have walked away, so it must not be dropped.
    /// </summary>
    public static async Task CountdownRestartAsync(FrameworkElement page, Action<string> showError)
    {
        while (Dialogs.AnyOpen || !Activity.CanExit)
        {
            await Task.Delay(200);
        }

        if (Activity.CloseWhenDone)
        {
            return;
        }

        int left = RestartCountdownSeconds;
        var text = Dialogs.Text(Strings.Format("Restart_Countdown", left));
        var dialog = Dialogs.Create(page.XamlRoot, Strings.Get("Restart_Title"), text, primary: Strings.Get("Restart_Now"), secondary: null, close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Close;
        bool expired = false;
        var timer = page.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick += (_, _) =>
        {
            left--;
            text.Text = Strings.Format("Restart_Countdown", left);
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
            Restart(showError);
        }
    }

    /// <summary>
    /// Restarts Windows now, unless a driver install, rollback or device fix is running: in this window (another tab)
    /// or in another DYDUŚ process (the CLI), which holds the run lock. WHY here and not at each button: every
    /// restart button and the countdown come through here, and a restart in the middle of an install can leave a
    /// device half updated.
    /// </summary>
    public static void Restart(Action<string> showError)
    {
        if (!Activity.CanExit || !RunLockFree())
        {
            showError(Strings.Get("Error_RestartBusy"));
            return;
        }

        if (EngineCalls.Current.Restart() is { } error)
        {
            showError(Strings.Format("Error_Restart", error));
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
    public static string Status(RunNumbers now, Func<int, string> nameOf)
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
            _ => Strings.Get("Update_Working"),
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
