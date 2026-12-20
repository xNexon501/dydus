using Dydus.Core.History;

namespace Dydus.Engine;

/// <summary>Which drivers in the history still wait for Windows to be restarted.</summary>
public static class PendingRestart
{
    /// <summary>When Windows was started. A shutdown with fast startup does not count, and it does not finish a driver install either.</summary>
    public static DateTimeOffset WindowsStarted => DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <param name="windowsStarted">When Windows was started. An older entry has had its restart.</param>
    public static bool IsDue(HistoryEntry entry, DateTimeOffset windowsStarted)
    {
        ArgumentNullException.ThrowIfNull(entry);

        // WHY the message for a rollback: its result has no "restart needed" of its own.
        bool asked = entry is { Result: InstallResult.RebootRequired } or { RestartNeeded: true }
            || (entry.Result == InstallResult.RolledBack && entry.Message?.StartsWith(Updater.RestartReason, StringComparison.Ordinal) == true);
        return asked && entry.Time > windowsStarted;
    }

    public static bool IsDue(InstallHistory history, DateTimeOffset windowsStarted)
    {
        ArgumentNullException.ThrowIfNull(history);
        return history.Entries.Any(e => IsDue(e, windowsStarted));
    }
}
