using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Sources;
using Dydus.Sources.WindowsUpdate;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>
/// The results of a check are shown before Windows Update has answered, and its answer goes into the shown list. WHY: it takes 5 to 80
/// seconds, all other sources together about one.
/// </summary>
public sealed partial class DriversPage
{
    /// <summary>The wait for Windows Update; null when the shown results don't wait for it.</summary>
    private AnswerWait? _wait;

    private int _holds;

    /// <summary>What the last run left to do for after the restart, see <see cref="GoOnOnceAnswered"/>; null for nothing.</summary>
    private Func<Task>? _goOn;

    /// <param name="cancel">Stops the check that waits. Disposed once it has ended.</param>
    private sealed class AnswerWait(CancellationTokenSource cancel)
    {
        public CancellationTokenSource Cancel { get; } = cancel;

        /// <summary>Puts the answer into the results; null until it came.</summary>
        public Action? Take { get; set; }

        /// <summary>Ends when all of that is done, or nobody waits for the answer any more.</summary>
        public TaskCompletionSource Over { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <param name="shown">The results on the screen, as the check gave them.</param>
    /// <param name="whole">The same check, which ends with Windows Update's answer.</param>
    /// <param name="cancel">Stops that check. Disposed here.</param>
    private async void WaitForWindowsUpdate(CheckResults shown, Task<CheckRun> whole, CancellationTokenSource cancel)
    {
        var wait = new AnswerWait(cancel);
        _wait = wait;
        Activity.WindowsUpdateAnswer = wait.Over.Task;
        CheckRun run;
        try
        {
            run = await whole;
        }
        catch (Exception) when (cancel.IsCancellationRequested)
        {
            // Other results took the list over.
            shown.Log.Log("Windows Update is not waited for any longer");
            shown.Log.SaveAgain();
            return;
        }
        catch (Exception ex)
        {
            // WHY every other one: an async void method. The list stays, and says that Windows Update is missing from it.
            shown.Log.Log($"Windows Update ended with an unexpected error: {ex}");
            var failure = new SourceFailure(WindowsUpdateSource.SourceName, SourceProblem.Own) { Technical = Engine.ErrorDetails.Of(ex) };
            run = shown.Run with { WuaFailed = true, Failures = [failure, .. shown.Run.Failures] };
        }
        finally
        {
            cancel.Dispose();
        }

        wait.Take = () => TakeAnswer(shown, run);
        TakeHeldAnswer();
    }

    /// <summary>Puts the answer into the results if it is there and nothing holds it.</summary>
    private async void TakeHeldAnswer()
    {
        if (_holds > 0 || _wait is not { Take: { } take } wait)
        {
            return;
        }

        _wait = null;
        take();
        await GoOnAsync();
        wait.Over.SetResult();
    }

    private void TakeAnswer(CheckResults first, CheckRun whole)
    {
        // WHY by the log: every check has its own, and the results of this one may have changed since (an update run, a rollback).
        if (_results is not { } results || !ReferenceEquals(results.Log, first.Log))
        {
            return;
        }

        results.Log.Finish();
        LogOutcome(results.Log, whole, results.CardFailed);
        var run = UpdateChecker.Complete(first.Run, results.Run, whole, results.Platform, results.History);
        var late = UpdateChecker.NewOffers(results.Run, run);
        WindowsUpdateList.Show(run);
        _results = results with
        {
            Run = run,
            WaitsForWindowsUpdate = false,
            Time = DateTimeOffset.Now,
            FoundLater = results.FoundLater + late.Count,
            CameLate = late,
        };

        // WHY without the ticks of these devices: they were about another driver, or there was none.
        BuildList(Without(CurrentTicks(), late));
        _ticksAfterRun = _ticksAfterRun is { } ticks ? Without(ticks, late) : null;
        if (ResultsPanel.Visibility == Visibility.Visible)
        {
            // Devices the catalog was too busy for wait until now, too.
            ScheduleContinue(_results.Pending);
        }
    }

    private static int Offers(CheckRun run) => run.Results.Count(r => r.Status == DeviceStatus.UpdateAvailable);

    /// <summary>Other results take the list over: Windows Update's answer to the shown ones is not wanted any more.</summary>
    private void StopWaiting()
    {
        if (_wait is not { } wait)
        {
            return;
        }

        _wait = null;
        if (wait.Take is null)
        {
            _ = wait.Cancel.CancelAsync();
        }

        wait.Over.SetResult();
    }

    /// <summary>
    /// After a run that ended before Windows Update answered: what is left may go in after the restart, but only once the answer is
    /// known. WHY without what was offered only since the run: nobody has agreed to that, and after the restart nobody is asked. A
    /// device that was ticked gets the newest driver there is then, as always.
    /// </summary>
    /// <param name="leftOut">What the user did not tick, see <see cref="LeftOut"/>.</param>
    /// <param name="history">The history right after the run.</param>
    /// <param name="remember">Makes the note for the restart.</param>
    private Func<Task> GoOnOnceAnswered(IReadOnlyList<string> leftOut, UpdateOutcome outcome, InstallHistory history, Func<IReadOnlyCollection<string>, bool> remember)
    {
        var summary = _summary;
        var ended = _results!.Run;
        string? newest = NewestOf(history);
        return async () =>
        {
            var run = _results!.Run;
            var since = UpdateChecker.NewOffers(ended, run);
            List<string> all = [.. leftOut, .. FirstIds(run.Results.Where(r => since.Contains(r.Device.InstanceId)).Select(r => r.Device))];
            if (await Task.Run(Remember) && ReferenceEquals(_summary, summary))
            {
                UpdateStatus.Text = RunText.NextStep(outcome, goesOn: true);
            }

            bool Remember()
            {
                try
                {
                    // WHY the lock and the history: a later install or rollback has taken the permission back, as it may have changed
                    // what the user wants.
                    using var runLock = EngineCalls.Current.TakeRunLock();
                    return runLock is not null && EngineCalls.Current.OpenHistory(out _) is { } now && NewestOf(now.Current) == newest && remember(all);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        };

        static string? NewestOf(InstallHistory all) => all.Entries is [.., var last] ? last.Id : null;
    }

    private async Task GoOnAsync()
    {
        if (_goOn is { } goOn)
        {
            _goOn = null;
            await goOn();
        }
    }

    private static Dictionary<string, bool> Without(IReadOnlyDictionary<string, bool> ticks, IReadOnlySet<string> devices) =>
        ticks.Where(t => !devices.Contains(t.Key)).ToDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Keeps the answer out of the results until the returned object is disposed. WHY: what is installed must be what the user saw in the
    /// question, and a run or a rollback changes the results it started with.
    /// </summary>
    private Hold HoldAnswer()
    {
        _holds++;
        return new Hold(this);
    }

    private sealed partial class Hold(DriversPage page) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (!_released)
            {
                _released = true;
                page._holds--;
                page.TakeHeldAnswer();
            }
        }
    }
}
