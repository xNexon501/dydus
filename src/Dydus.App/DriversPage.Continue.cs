using Dydus.Core.Logging;
using Dydus.Engine;

namespace Dydus.App;

/// <summary>
/// Devices the Microsoft Update Catalog's request budget didn't reach: checked automatically once the budget is free
/// again, while the results stay on screen. WHY automatic: the catalog answers only about 18 requests per 5 minutes,
/// so a PC with many devices can't be covered at once, and the user shouldn't have to come back and click.
/// </summary>
public sealed partial class DriversPage
{
    private CancellationTokenSource? _continueCancel;
    private Task? _continuing;
    private bool _stopping;

    /// <summary>When (<see cref="Environment.TickCount64"/>) the countdown reaches zero and the quota is read again.</summary>
    private long _continueAt;

    /// <summary>How long until the next round, for the status line.</summary>
    private TimeSpan _continueWait;

    /// <summary>The running round's progress, for the status line; null when none runs.</summary>
    private (int Done, int Total)? _round;

    /// <summary>Starts the countdown to the next round when there is something left to check.</summary>
    private void ScheduleContinue(int notChecked)
    {
        _quotaTimer.Stop();
        if (notChecked > 0)
        {
            _continueAt = 0;
            OnQuotaTick();
            _quotaTimer.Start();
        }

        UpdateStatusLine();
    }

    private void OnQuotaTick()
    {
        // WHY _cancel too: a scan, an Acer pack check or an update run is going on; it takes over the list.
        if (_updating || _results is not { Pending: > 0 } results || _continuing is not null || _cancel is not null)
        {
            _quotaTimer.Stop();
            return;
        }

        // WHY counted down in memory: the quota is a file, and reading it every second on the UI thread can stutter.
        // It is read again when the countdown ends, in case another check (the GPU tab, the CLI) used the catalog.
        var wait = TimeSpan.FromMilliseconds(_continueAt - Environment.TickCount64);
        if (wait <= TimeSpan.Zero)
        {
            wait = EngineCalls.Current.CatalogWait();
            _continueAt = Environment.TickCount64 + (long)wait.TotalMilliseconds;
        }

        if (wait > TimeSpan.Zero)
        {
            // WHY only whole minutes are shown: a line that changes every second draws the eye away from the list.
            bool minutePassed = Math.Ceiling(wait.TotalMinutes) != Math.Ceiling(_continueWait.TotalMinutes);
            _continueWait = wait;
            if (minutePassed)
            {
                UpdateStatusLine();
            }

            return;
        }

        _quotaTimer.Stop();

        // WHY only when still running: ContinueAsync clears _continuing when it ends, and if it ended before returning,
        // a stored finished task would block every later round.
        var round = ContinueAsync(results);
        if (!round.IsCompleted)
        {
            _continuing = round;
        }
    }

    private async Task ContinueAsync(CheckResults results)
    {
        int pending = results.Pending;
        _round = (0, pending);
        UpdateStatusLine();
        using var cancel = new CancellationTokenSource();
        _continueCancel = cancel;
        int? left = null;
        try
        {
            var progress = new Progress<CheckEvent>(e =>
            {
                // WHY the check of _round: a report can come after the round has ended.
                if (e is CatalogProgressed p && _round is not null)
                {
                    _round = (p.Done, p.Total);
                    UpdateStatusLine();
                }
            });
            // WHY into the shown check's log: it then tells what each background round asked and found.
            results.Log.Log($"Microsoft Update Catalog: checking the {pending} devices not checked yet");
            var log = LogTo(results.Log);
            var run = await Task.Run(
                () => EngineCalls.Current.ContinueCheck(results.Run, results.Platform, EngineCalls.Current.OpenHistory(out _)?.Current, progress, log, cancel.Token),
                cancel.Token);

            // WHY the cancel too: a round asked to stop can still finish (cancelled after its last request); what took
            // over the list must not get this round's results or a new countdown.
            if (cancel.IsCancellationRequested || !ReferenceEquals(_results, results))
            {
                results.Log.Log("Microsoft Update Catalog round stopped");
                results.Log.SaveAgain();
                return;
            }

            var lookedUp = results.Run.Results.Where(r => r.CatalogPending).Select(r => r.Device.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            LogSummary(results.Log, run, run.Results.Where(r => lookedUp.Contains(r.Device.InstanceId)));
            static int Offers(CheckRun r) => r.Results.Count(d => d.Status == DeviceStatus.UpdateAvailable);
            var next = results with { Run = run, FoundLater = results.FoundLater + Math.Max(0, Offers(run) - Offers(results.Run)) };
            left = next.Pending;
            _round = null;
            _results = next with { AllChecked = left == 0 };
            BuildList(CurrentTicks());
        }
        catch (OperationCanceledException)
        {
            // Stopped for a new scan, an Acer pack check or an update run; they take over the list. WHY saved: the
            // lines this round added stay in the check's log file.
            results.Log.Log("Microsoft Update Catalog round stopped");
            results.Log.SaveAgain();
        }
        catch (Exception ex)
        {
            // WHY every exception: this runs unobserved from a timer, so nothing may escape it. The list stays usable.
            if (ReferenceEquals(_results, results))
            {
                _results = results with { RoundFailed = true };
            }

            ShowWarning(Strings.Get("Warning_ContinueFailed"));
            results.Log.Log($"Microsoft Update Catalog round failed: {ex.Message}");
            results.Log.SaveAgain();
        }
        finally
        {
            _continueCancel = null;
            _continuing = null;
            _round = null;
        }

        // After the finally: the next round must not start while this one still counts as running.
        if (left is { } n)
        {
            ScheduleContinue(n);
        }
        else
        {
            UpdateStatusLine();
        }
    }

    /// <summary>
    /// Stops the background check before a scan, an Acer pack check or an update run takes over the list. False when
    /// another click already waits for that. WHY: the results stay clickable while a running round stops, and two
    /// clicks must not start two runs.
    /// </summary>
    private async Task<bool> TakeOverAsync()
    {
        if (_stopping)
        {
            return false;
        }

        _stopping = true;
        try
        {
            await StopContinuingAsync();
        }
        finally
        {
            _stopping = false;
        }

        return true;
    }

    /// <summary>Stops the countdown and a running continuation, and waits until it has ended.</summary>
    private async Task StopContinuingAsync()
    {
        _quotaTimer.Stop();
        if (_continuing is not { } running)
        {
            return;
        }

        await (_continueCancel?.CancelAsync() ?? Task.CompletedTask);
        await running;
    }
}
