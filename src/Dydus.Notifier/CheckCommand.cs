using System.Globalization;
using Dydus.Core.Background;
using Dydus.Engine;

namespace Dydus.Notifier;

/// <summary><c>--check</c>: the scheduled task's run.</summary>
internal static class CheckCommand
{
    /// <summary>WHY below the task's 1 h limit: the check ends on its own and still notifies what it found, rather than being killed.</summary>
    private static readonly TimeSpan _limit = TimeSpan.FromMinutes(45);

    public static NotifierExit Run()
    {
        var settings = NotificationFile.LoadSettings();
        var text = NotificationText.For(settings.Language, CultureInfo.CurrentUICulture);
        BackgroundCheckResult result;
        using (var cts = new CancellationTokenSource(_limit))
        {
            try
            {
                result = BackgroundCheck.RunAsync(settings, text, log: null, cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                return NotifierExit.Failed;
            }
        }

        // WHY read only now: a click on an older notification during the check changed the file; reading it at the
        // start would undo that change.
        NotificationPlan plan = null!;
        var running = BackgroundCheck.RunningVersion;
        var state = NotificationFile.Update(
            state =>
            {
                plan = state.Plan(result.Found, settings.Ignored);
                return state with { Found = [.. plan.Drivers, .. plan.GraphicsCards], Offline = result.Offline, Incomplete = result.Incomplete };
            },
            resetUnreadable: true);

        var release = result.Latest is { } latest && state.NotifiesRelease(latest.Version, running) ? latest.Version : null;
        Toasts.ShowAll(text, plan, release, running);
        return NotifierExit.Ok;
    }
}
