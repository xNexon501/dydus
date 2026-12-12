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
            RestorePointReady => Strings.Get("RestorePoint_Created"),
            RestorePointReused u => u.Point.CreationTime is { } time
                ? Strings.Format("RestorePoint_Reused", time.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture))
                : Strings.Get("RestorePoint_ReusedNoTime"),
            RestorePointSkipped => Strings.Get("RestorePoint_Skipped"),
            _ => null,
        };
    }

    /// <summary>
    /// An item's line while it waits for the Microsoft Update Catalog request limit. WHY a clock time and not a live
    /// countdown: the wait is fixed when it starts, so the time it ends needs no timer. The 59 s round the minute up,
    /// so the time shown is never already past while the item still waits.
    /// </summary>
    public static string CatalogWait(TimeSpan wait) =>
        Strings.Format("Item_WaitingForCatalog", DateTime.Now.Add(wait).AddSeconds(59).ToString("t", System.Globalization.CultureInfo.CurrentCulture));

    /// <summary>The summary title and the line under it.</summary>
    public static (string Title, string Status) Summary(UpdateOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var parts = new List<string>();
        void Count(Core.History.InstallResult result, string key)
        {
            int n = outcome.Entries.Count(e => e.Result == result);
            if (n > 0)
            {
                parts.Add(Strings.Format(key, n));
            }
        }

        Count(Core.History.InstallResult.Installed, "Summary_Installed");
        Count(Core.History.InstallResult.RebootRequired, "Summary_RebootRequired");
        Count(Core.History.InstallResult.KeptCurrent, "Summary_KeptCurrent");
        Count(Core.History.InstallResult.Failed, "Summary_Failed");
        string counts = string.Join(", ", parts);

        string title = outcome.Stop switch
        {
            UpdateStop.NoRestorePoint => Strings.Get("Summary_NoRestorePoint"),
            UpdateStop.Cancelled => Strings.Format("Summary_Stopped", counts),
            _ => Strings.Format("Summary_Done", counts),
        };
        string status = outcome.Stop == UpdateStop.NoRestorePoint
            ? Strings.Format("Summary_NoRestorePointWhy", outcome.RestorePointError ?? "")
            : outcome.RebootRequired ? Strings.Get("Summary_RestartToFinish") : "";
        return (title, status);
    }
}
