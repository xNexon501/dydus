using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>The Windows that runs now, to compare a history entry with.</summary>
/// <param name="Started">When it was started. A shutdown with fast startup does not count, and it does not finish a driver install either.</param>
/// <param name="Mark">See <see cref="WindowsSession"/>.</param>
public sealed record RunningWindows(DateTimeOffset Started, string? Mark)
{
    public static RunningWindows Now => new(DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64), WindowsSession.Read());
}

/// <summary>Which drivers in the history still wait for Windows to be restarted.</summary>
public static class PendingRestart
{
    /// <summary>What was done works only after a restart of Windows, whether that has happened or not.</summary>
    public static bool Asked(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        // WHY the message for a rollback: its result has no "restart needed" of its own.
        return entry is { Result: InstallResult.RebootRequired } or { RestartNeeded: true }
            || (entry.Result == InstallResult.RolledBack && entry.Message?.StartsWith(Updater.RestartReason, StringComparison.Ordinal) == true);
    }

    /// <summary>Whether <paramref name="entry"/> asked for a restart that has not happened yet.</summary>
    /// <remarks>WHY the time for an entry without a mark: versions before 0.7 did not write one.</remarks>
    public static bool IsDue(HistoryEntry entry, RunningWindows windows)
    {
        ArgumentNullException.ThrowIfNull(windows);
        return Asked(entry) && (entry.Session is { } session ? session == windows.Mark : entry.Time > windows.Started);
    }

    public static bool IsDue(InstallHistory history, RunningWindows windows)
    {
        ArgumentNullException.ThrowIfNull(history);
        return history.Entries.Any(e => IsDue(e, windows));
    }
}
