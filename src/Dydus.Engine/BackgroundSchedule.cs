using System.Security.Principal;
using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Core.Settings;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>What the task in DYDUŚ's place in Task Scheduler (<c>\Dydus\Check for updates</c>) is.</summary>
public enum BackgroundTaskKind
{
    /// <summary>The background check, for this account: the check is on.</summary>
    Check,

    /// <summary>
    /// The short-lived <c>--unregister</c> task: turning the check off was interrupted (e.g. the app was closed).
    /// Turning off again finishes it.
    /// </summary>
    Leftover,

    /// <summary>A task this version doesn't recognize, for this account. Turning off removes it.</summary>
    Unknown,

    /// <summary>
    /// The task of another account on this PC (the task's name is the same for every account). Left alone: changing
    /// it would take over the other user's check and leave their registration and files behind.
    /// </summary>
    OtherUser,
}

/// <summary>The task in DYDUŚ's place in Task Scheduler.</summary>
/// <param name="Frequency">How often the check runs (<see cref="BackgroundTaskKind.Check"/> only).</param>
/// <param name="NextRun">Local time of the next run, or null when none is scheduled.</param>
/// <param name="LastRun">Local time of the last run, or null when it never ran.</param>
/// <param name="LastResult">What the last run ended with.</param>
/// <param name="LastResultCode">The same as Task Scheduler reports it (exit code or status), for <see cref="LastCheckResult.Other"/>.</param>
/// <param name="Enabled">False when it was disabled in Task Scheduler.</param>
/// <param name="Command">The program the task runs.</param>
/// <param name="OtherUser">The other account's name (<see cref="BackgroundTaskKind.OtherUser"/> only).</param>
public sealed record BackgroundStatus(
    BackgroundTaskKind Kind,
    CheckFrequency? Frequency,
    DateTime? NextRun,
    DateTime? LastRun,
    LastCheckResult LastResult,
    int LastResultCode,
    bool Running,
    bool Enabled,
    string Command,
    string? OtherUser)
{
    public bool IsOn => Kind == BackgroundTaskKind.Check;

    /// <summary>The task runs a notifier other than the one next to this app (the app was moved or copied).</summary>
    public bool NotifierElsewhere => !string.Equals(Command, BackgroundSchedule.NotifierPath, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Turns the background check on and off and starts it, for the app's Settings. Needs an elevated process.</summary>
public static class BackgroundSchedule
{
    /// <summary>How long turning off waits for the notifier to remove its registration.</summary>
    private static readonly TimeSpan _unregisterWait = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan _stopWait = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan _poll = TimeSpan.FromMilliseconds(250);

    /// <summary>The notifier, shipped next to the app (one folder above the installed CLI).</summary>
    public static string NotifierPath => BackgroundCommands.NotifierPathFor(AppContext.BaseDirectory);

    /// <summary>The task in DYDUŚ's place, or null when there is none (the check is off).</summary>
    /// <exception cref="ScheduledTaskException">Task Scheduler could not be asked.</exception>
    public static BackgroundStatus? Read()
    {
        if (ScheduledTask.Find(CheckTask.Folder, CheckTask.Name) is not { } info)
        {
            return null;
        }

        var definition = CheckTask.Describe(info.Xml);
        string? otherUser = OtherAccount(definition?.UserId);
        var kind = otherUser is not null ? BackgroundTaskKind.OtherUser
            : definition?.Frequency is not null ? BackgroundTaskKind.Check
            : definition is { IsUnregister: true } ? BackgroundTaskKind.Leftover
            : BackgroundTaskKind.Unknown;
        return new BackgroundStatus(
            kind,
            definition?.Frequency,
            info.NextRun,
            info.LastRun,
            LastCheck.Classify(info.LastResult),
            info.LastResult,
            info.Running,
            info.Enabled,
            definition?.Command ?? "",
            otherUser);
    }

    /// <summary>
    /// Turns the check on, or changes how often it runs: writes the settings copy the notifier reads, then registers the
    /// task (first run tomorrow at this time). Also replaces a leftover or unknown task of this account.
    /// </summary>
    /// <param name="settings">Read when the copy is written, so it is the newest.</param>
    /// <exception cref="FileNotFoundException">The notifier is not next to the app.</exception>
    /// <exception cref="InvalidOperationException">The task is another account's.</exception>
    /// <exception cref="IOException">The settings copy could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The same, or the app could not act as the logged-on user.</exception>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused the task.</exception>
    public static void TurnOn(CheckFrequency frequency, Func<AppSettings> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string notifier = NotifierPath;
        if (!File.Exists(notifier))
        {
            throw new FileNotFoundException($"{BackgroundCommands.NotifierFileName} is missing next to the app.", notifier);
        }

        RefuseOtherUser(Read());

        // First: it also fails when the app can't act as the logged-on user, the one the task would run as.
        NotificationFile.WriteSettings(settings());
        ScheduledTask.Register(CheckTask.Folder, CheckTask.Name, CheckTask.BuildXml(notifier, CurrentUserSid(), frequency, DateTime.Now));
    }

    /// <summary>"Check now": starts the task, so the check runs as the user like a scheduled one.</summary>
    /// <returns>
    /// False when nothing was started: the check is off or disabled, or a check is already running (the task allows one
    /// at a time, so Task Scheduler would drop the new start without an error).
    /// </returns>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused to start it.</exception>
    public static bool CheckNow() =>
        Read() is { IsOn: true, Running: false, Enabled: true } && ScheduledTask.Run(CheckTask.Folder, CheckTask.Name);

    /// <summary>Writes the settings copy for the notifier when the check is on (after the app saved its settings).</summary>
    /// <param name="settings">Read when the copy is written, so it is the newest.</param>
    /// <returns>False when the check is off and nothing was written.</returns>
    /// <exception cref="ScheduledTaskException">Task Scheduler could not be asked.</exception>
    /// <exception cref="IOException">The copy could not be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The same, or the app could not act as the logged-on user.</exception>
    public static bool SyncSettings(Func<AppSettings> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Read() is not { IsOn: true })
        {
            return false;
        }

        NotificationFile.WriteSettings(settings());
        return true;
    }

    /// <summary>
    /// Turns the check off and leaves nothing of it behind: stops a running check, has the notifier the task runs remove
    /// its notification registration (see <see cref="CheckTask.BuildUnregisterXml"/>), deletes the task, then the files
    /// in the user's profile. Also finishes an interrupted turn-off.
    /// </summary>
    /// <returns>
    /// False when the registration may still be there: the notifier the task ran is gone (the app was moved), or it did
    /// not finish in time or failed.
    /// </returns>
    /// <param name="anotherAccountToo">
    /// Also deletes a task another account turned on, without its registration (only that account can remove it). For
    /// the uninstaller: the notifier the task runs is about to be deleted.
    /// </param>
    /// <exception cref="InvalidOperationException">The task is another account's (and <paramref name="anotherAccountToo"/> is false).</exception>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused.</exception>
    /// <exception cref="IOException">The files could not be deleted (the task is gone then).</exception>
    /// <exception cref="UnauthorizedAccessException">The same, or the app could not act as the logged-on user.</exception>
    public static bool TurnOff(bool anotherAccountToo = false)
    {
        bool unregistered = true;
        if (Read() is { } status)
        {
            if (anotherAccountToo && status.Kind == BackgroundTaskKind.OtherUser)
            {
                ScheduledTask.Stop(CheckTask.Folder, CheckTask.Name);
                WaitWhile(info => info.Running, _stopWait);
                ScheduledTask.Delete(CheckTask.Folder, CheckTask.Name);
                return false;
            }

            RefuseOtherUser(status);

            // Always stopped first: a check still running would write its files again after they were deleted.
            ScheduledTask.Stop(CheckTask.Folder, CheckTask.Name);

            // WHY wait: the task allows one instance at a time, so a start while the stopped one is still ending
            // would be ignored.
            WaitWhile(info => info.Running, _stopWait);

            // WHY the task's own notifier and not the one next to this app: the registration belongs to the exe path
            // that made it. Only a program with the notifier's name is started.
            string notifier = status.Command;
            if (WindowsPath.IsFullyQualified(notifier)
                && string.Equals(Path.GetFileName(notifier), BackgroundCommands.NotifierFileName, StringComparison.OrdinalIgnoreCase)
                && File.Exists(notifier))
            {
                ScheduledTask.Register(CheckTask.Folder, CheckTask.Name, CheckTask.BuildUnregisterXml(notifier, CurrentUserSid()));
                unregistered = RunAndWait();
            }
            else
            {
                unregistered = false;
            }

            ScheduledTask.Delete(CheckTask.Folder, CheckTask.Name);
        }

        NotificationFile.DeleteAll();
        return unregistered;
    }

    private static void RefuseOtherUser(BackgroundStatus? status)
    {
        if (status is { Kind: BackgroundTaskKind.OtherUser })
        {
            throw new InvalidOperationException(
                $"The background check is turned on for another account on this PC ({status.OtherUser}). Turn it off from that account first.");
        }
    }

    /// <summary>Starts the task and waits until the run it started ended; true when it ended with exit code 0.</summary>
    private static bool RunAndWait()
    {
        // Task Scheduler keeps the last run time in whole seconds.
        var now = DateTime.Now;
        var started = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, now.Kind);
        if (!ScheduledTask.Run(CheckTask.Folder, CheckTask.Name))
        {
            return false;
        }

        var info = WaitWhile(info => info.Running || info.LastRun is not { } last || last < started || info.LastResult == ScheduledTask.SchedTaskRunning, _unregisterWait);
        return info is { Running: false, LastResult: 0 } && info.LastRun >= started;
    }

    /// <summary>Reads the task until <paramref name="busy"/> is false or the time is up; the last state read (null: gone).</summary>
    private static ScheduledTaskInfo? WaitWhile(Func<ScheduledTaskInfo, bool> busy, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (true)
        {
            var info = ScheduledTask.Find(CheckTask.Folder, CheckTask.Name);
            if (info is null || !busy(info) || DateTime.UtcNow >= deadline)
            {
                return info;
            }

            Thread.Sleep(_poll);
        }
    }

    /// <summary>
    /// The account the task runs as: the one running the app. <see cref="TurnOn"/> writes the settings copy first, which
    /// is refused when the logged-on user (the shell's) is another account.
    /// </summary>
    private static string CurrentUserSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.Value ?? throw new UnauthorizedAccessException("The current account has no SID.");
    }

    /// <summary>
    /// The account name when the task's <paramref name="userId"/> is another account than this process's, else null.
    /// DYDUŚ writes a SID; a name (a task someone else made) is translated. A user ID that can't be resolved counts as
    /// another account: better to leave a task alone than to take it over.
    /// </summary>
    private static string? OtherAccount(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        SecurityIdentifier? sid;
        try
        {
            sid = userId.StartsWith("S-", StringComparison.OrdinalIgnoreCase)
                ? new SecurityIdentifier(userId)
                : (SecurityIdentifier)new NTAccount(userId).Translate(typeof(SecurityIdentifier));
        }
        catch (SystemException)
        {
            // Not a SID or name Windows knows (ArgumentException, IdentityNotMappedException), or the lookup failed
            // (Learn: Translate throws SystemException for a Win32 error).
            return userId;
        }

        using var self = WindowsIdentity.GetCurrent();
        if (sid == self.User)
        {
            return null;
        }

        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (SystemException)
        {
            return sid.Value;
        }
    }
}
