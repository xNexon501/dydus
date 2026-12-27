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
    /// <summary>Ends the wait for Windows Update; null when the shown results don't wait for it.</summary>
    private CancellationTokenSource? _waitCancel;

    /// <summary>Puts the answer into the list; set when it came while <see cref="HoldAnswer"/> was in force.</summary>
    private Action? _heldAnswer;

    private int _holds;

    /// <param name="shown">The results on the screen, as the check gave them.</param>
    /// <param name="whole">The same check, which ends with Windows Update's answer.</param>
    /// <param name="cancel">Stops that check. Disposed here.</param>
    private async void WaitForWindowsUpdate(CheckResults shown, Task<CheckRun> whole, CancellationTokenSource cancel)
    {
        _waitCancel = cancel;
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
            if (ReferenceEquals(_waitCancel, cancel))
            {
                _waitCancel = null;
            }

            cancel.Dispose();
        }

        _heldAnswer = () => TakeAnswer(shown, run);
        TakeHeldAnswer();
    }

    private void TakeHeldAnswer()
    {
        if (_holds == 0 && _heldAnswer is { } take)
        {
            _heldAnswer = null;
            take();
        }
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
        WindowsUpdateList.Show(run);
        _results = results with
        {
            Run = run,
            WaitsForWindowsUpdate = false,
            Time = DateTimeOffset.Now,
            FoundLater = results.FoundLater + Math.Max(0, Offers(run) - Offers(results.Run)),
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
        _heldAnswer = null;
        _ = _waitCancel?.CancelAsync();
        _waitCancel = null;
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
        public void Dispose()
        {
            page._holds--;
            page.TakeHeldAnswer();
        }
    }
}
