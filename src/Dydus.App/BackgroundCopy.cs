using System.Text.Json;
using Dydus.Windows;

namespace Dydus.App;

/// <summary>What the Settings section and the results screen's offer share about the background check.</summary>
internal static class BackgroundCopy
{
    /// <summary>
    /// Writes of the settings copy (after a save, and when the check is turned on) run one at a time, each with the
    /// settings current when it writes. WHY: the copy is written through a fixed temporary file, and the newest settings
    /// must win.
    /// </summary>
    public static SemaphoreSlim Gate { get; } = new(1, 1);

    /// <summary>The errors a background check action reports (shown to the user) instead of ending the app.</summary>
    public static bool IsError(Exception ex) =>
        ex is ScheduledTaskException or IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or TimeoutException or InvalidOperationException;

    /// <summary>
    /// The user chose about the background check (the offer's buttons, or the switch in Settings): the results
    /// screen's offer is not shown again. A failed save only means it may be shown once more.
    /// </summary>
    public static void OfferAnswered()
    {
        if (!AppConfig.Settings.BackgroundOfferAnswered)
        {
            AppConfig.TrySave(AppConfig.Settings with { BackgroundOfferAnswered = true }, out _);
        }
    }
}
