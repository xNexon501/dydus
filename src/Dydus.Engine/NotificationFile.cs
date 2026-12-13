using System.Text.Json;
using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Core.Settings;

namespace Dydus.Engine;

/// <summary>
/// Reads and changes the background check's files in the user's profile. Used by the notifier (as the user) and by the
/// app's Settings (elevated: every access goes through <see cref="UserProfile.Run(Action)"/>).
/// </summary>
public static class NotificationFile
{
    private static readonly TimeSpan _wait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Reads the state, lets <paramref name="change"/> make the next one and saves it, while no other notifier or app
    /// does the same. WHY a lock: each click starts its own notifier, and a check may finish while the user clicks an
    /// older notification or undoes a rule in Settings; without it one of the changes would be lost.
    /// </summary>
    /// <param name="change">Returns null to leave the file as it is.</param>
    /// <param name="resetUnreadable">A file that can't be read is set aside (<c>.unreadable</c>) and the default state
    /// used. Only for the check: a click or an undo must not throw away the user's rules.</param>
    /// <exception cref="InvalidDataException">The file can't be read and <paramref name="resetUnreadable"/> is false.</exception>
    /// <exception cref="JsonException">The same.</exception>
    /// <exception cref="TimeoutException">Another notifier held the file too long.</exception>
    /// <exception cref="UnauthorizedAccessException">Also: the elevated app could not act as the user.</exception>
    public static NotificationState Update(Func<NotificationState, NotificationState?> change, bool resetUnreadable)
    {
        ArgumentNullException.ThrowIfNull(change);

        return Locked(() =>
        {
            var state = Load(resetUnreadable);
            if (change(state) is not { } next)
            {
                return state;
            }

            next.Save(BackgroundFiles.Notifications);
            return next;
        });
    }

    /// <summary>Runs <paramref name="work"/> as the logged-on user while no other notifier or app uses the file.</summary>
    private static NotificationState Locked(Func<NotificationState> work)
    {
        // WHY the lock is taken as the user too: a named object gets its default security from the token that creates
        // it, and one the elevated app created could not be opened by the notifier.
        return UserProfile.Run(() =>
        {
            // Local\: one lock per logon session; the notifier and the app run in the user's own.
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
                // The other notifier ended without releasing it; the lock is ours now. Its file write is atomic
                // (temporary file + replace), so the file is whole.
            }

            try
            {
                return work();
            }
            finally
            {
                gate.ReleaseMutex();
            }
        });
    }

    /// <summary>
    /// The notification state for showing it, or the default when there is no file yet. WHY under the lock too: the file
    /// is saved by replacing it, and that fails while somebody reads it; a check would then end without a notification.
    /// </summary>
    /// <exception cref="InvalidDataException">The file can't be read.</exception>
    /// <exception cref="JsonException">The same.</exception>
    /// <exception cref="IOException">The same.</exception>
    /// <exception cref="TimeoutException">A notifier held the file too long.</exception>
    /// <exception cref="UnauthorizedAccessException">Also: the elevated app could not act as the user.</exception>
    public static NotificationState Read() => Locked(() => NotificationState.Load(BackgroundFiles.Notifications));

    /// <summary>The app's settings as its copy has them; the defaults when the app hasn't written one or it can't be read.</summary>
    public static AppSettings LoadSettings()
    {
        try
        {
            return UserProfile.Run(() => AppSettings.Load(BackgroundFiles.Settings));
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            // Only the notifications depend on it; the app writes a fresh copy at its next save.
            return AppSettings.Default;
        }
    }

    /// <summary>Writes the copy of the app's settings the notifier reads.</summary>
    /// <exception cref="IOException">It could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The same, or the elevated app could not act as the user.</exception>
    public static void WriteSettings(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        UserProfile.Run(() =>
        {
            Directory.CreateDirectory(BackgroundFiles.Folder);
            settings.Save(BackgroundFiles.Settings);
        });
    }

    /// <summary>
    /// Deletes the background check's files (settings copy, notification state and what was set aside next to them)
    /// and their folder when that is then empty. Turning the check off leaves nothing of it behind.
    /// </summary>
    /// <exception cref="IOException">A file could not be deleted.</exception>
    /// <exception cref="UnauthorizedAccessException">The same, or the elevated app could not act as the user.</exception>
    public static void DeleteAll() => UserProfile.Run(() =>
    {
        string folder = BackgroundFiles.Folder;
        if (!Directory.Exists(folder))
        {
            return;
        }

        // WHY only our own names, never a recursive delete: whatever else is in the folder isn't ours to remove.
        foreach (string name in new[] { BackgroundFiles.Settings, BackgroundFiles.Notifications })
        {
            File.Delete(name);
            File.Delete(name + ".tmp");
            File.Delete(name + ".unreadable");
        }

        if (!Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    });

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
