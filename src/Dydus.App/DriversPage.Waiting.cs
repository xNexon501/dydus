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

    /// <param name="cancel">Stops the check that waits. Disposed once it has ended.</param>
    private sealed class AnswerWait(CancellationTokenSource cancel)
    {
        public CancellationTokenSource Cancel { get; } = cancel;

        /// <summary>Puts the answer into the results; null until it came.</summary>
        public Action? Take { get; set; }

        /// <summary>What is left to do once the answer is in the results, see <see cref="GoOnOnceAnswered"/>.</summary>
        public Func<Task>? Then { get; set; }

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
        if (wait.Then is { } then)
        {
            await then();
        }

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
        BuildList(CurrentTicks());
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
    /// known. WHY without what only came with it: nobody has seen that, and after the restart nobody is asked.
    /// </summary>
    /// <param name="leftOut">What the user did not tick, see <see cref="LeftOut"/>; null when nothing may go on by itself.</param>
    /// <param name="remember">Makes the note for the restart.</param>
    private void GoOnOnceAnswered(IReadOnlyList<string>? leftOut, UpdateOutcome outcome, Func<IReadOnlyCollection<string>, Task<bool>> remember)
    {
        if (_wait is not { } wait)
        {
            return;
        }

        var summary = _summary;
        wait.Then = leftOut is null ? null : async () =>
        {
            var late = _results is { } results ? FirstIds(results.Run.Results.Where(r => results.CameLate.Contains(r.Device.InstanceId)).Select(r => r.Device)) : [];
            bool goesOn = await remember([.. leftOut, .. late]);
            if (goesOn && ReferenceEquals(_summary, summary))
            {
                UpdateStatus.Text = RunText.NextStep(outcome, goesOn);
            }
        };
    }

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
