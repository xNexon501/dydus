using System.Text.Json;
using Dydus.Core.Background;
using Dydus.Core.Settings;
using Dydus.Engine;

namespace Dydus.Notifier;

/// <summary>Reads and changes the notifier's files.</summary>
internal static class StateFile
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Reads the state, lets <paramref name="change"/> make the next one and saves it, while no other notifier does the
    /// same. WHY a lock: each click starts its own notifier, and a check may finish while the user clicks an older
    /// notification; without it one of the two changes would be lost.
    /// </summary>
    /// <param name="change">Returns null to leave the file as it is.</param>
    /// <param name="resetUnreadable">A file that can't be read is set aside (<c>.unreadable</c>) and the default state
    /// used. Only for the check: a click must not throw away the user's rules.</param>
    /// <exception cref="InvalidDataException">The file can't be read and <paramref name="resetUnreadable"/> is false.</exception>
    /// <exception cref="JsonException">The same.</exception>
    /// <exception cref="TimeoutException">Another notifier held the file too long.</exception>
    public static NotificationState Update(Func<NotificationState, NotificationState?> change, bool resetUnreadable)
    {
        // Local\: one lock per logon session, the notifier only runs in the user's own.
        using var gate = new Mutex(initiallyOwned: false, @"Local\Dydus.Notifier.State");
        try
        {
            if (!gate.WaitOne(_wait))
            {
                throw new TimeoutException("Another DYDUŚ notifier is using the notification file.");
            }
        }
        catch (AbandonedMutexException)
        {
            // The other notifier ended without releasing it; the lock is ours now. Its file write is atomic (temporary
            // file + replace), so the file is whole.
        }

        try
        {
            var state = Load(resetUnreadable);
            if (change(state) is not { } next)
            {
                return state;
            }

            next.Save(BackgroundFiles.Notifications);
            return next;
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }

    /// <summary>The app's settings as its copy has them; the defaults when the app hasn't written one or it can't be read.</summary>
    public static AppSettings LoadSettings()
    {
        try
        {
            return AppSettings.Load(BackgroundFiles.Settings);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            // Only the notifications depend on it; the app writes a fresh copy at its next save.
            return AppSettings.Default;
        }
    }

    private static NotificationState Load(bool resetUnreadable)
    {
        string path = BackgroundFiles.Notifications;
        try
        {
            return NotificationState.Load(path);
        }
        catch (Exception ex) when (resetUnreadable && ex is InvalidDataException or JsonException)
        {
            // WHY set aside rather than overwrite: the rules stay recoverable by hand.
            File.Move(path, path + ".unreadable", overwrite: true);
            return NotificationState.Default;
        }
    }
}
