using Dydus.Core.Background;
using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>What was done before Windows was restarted, for the one summary after it.</summary>
/// <param name="Entries">Every entry of the runs that needed the restart.</param>
/// <param name="Note">What the user chose before the restart; <see cref="RestartNote.Continue"/> only when it may be done now.</param>
public sealed record RestartSummary(IReadOnlyList<HistoryEntry> Entries, RestartNote Note);

/// <summary>
/// The restart that finishes a driver update: when the user clicks it in DYDUŚ, the app opens once after the logon and, after
/// a finished run from a scan's results, does the rest; after any other restart the summary waits for its next start. Nothing
/// stays registered. Everything here is best effort: a failure costs the summary or the opening, never the restart or the
/// start of the app.
/// </summary>
public static class AfterRestart
{
    private static string NotePath => Path.Combine(SecureDirectory.Ensure("history").FullName, "restart.json");

    /// <summary>
    /// After a run of the Drivers tab: allows the rest to go in after the restart. Nothing when no driver waits for one
    /// (<see cref="HistoryFile.Add"/> has made the note otherwise).
    /// </summary>
    /// <param name="leftOut">
    /// Hardware IDs of devices with an update the user did not tick; null when nothing may go on by itself (the run was
    /// stopped, or its drivers came from a folder and not from a scan).
    /// </param>
    /// <param name="onlyMissing">See <see cref="RestartNote.OnlyMissing"/>.</param>
    /// <returns>The rest goes in by itself after a restart clicked in DYDUŚ.</returns>
    public static bool Remember(IReadOnlyCollection<string>? leftOut, bool withoutRestorePoint, bool onlyMissing)
    {
        bool goesOn = false;
        Quietly(() =>
        {
            if (Pending() is { } note)
            {
                (note with { LeftOut = leftOut?.ToList(), WithoutRestorePoint = withoutRestorePoint, OnlyMissing = onlyMissing }).Save(NotePath);
                goesOn = leftOut is not null;
            }
        });
        return goesOn;
    }

    /// <summary>Right before a restart the user clicked: the app will open by itself after it. Nothing when no driver waits for one.</summary>
    /// <param name="appPath">The app's exe.</param>
    public static void Prepare(string appPath) => Quietly(() =>
    {
        if (Pending() is not { } note)
        {
            return;
        }

        // WHY the shell's user: the app can run with another administrator's rights, and it is this user who logs on again.
        string user = ShellUser.Sid();
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        ScheduledTask.Register(CheckTask.Folder, RestartTask.Name, RestartTask.BuildXml(explorer, appPath, user, DateTimeOffset.Now));
        (note with { Continue = note.LeftOut is not null, Clicked = DateTimeOffset.Now, User = user }).Save(NotePath);
    });

    /// <summary>The restart did not happen: the app does not open by itself, and the next restart is an ordinary one.</summary>
    public static void Cancel()
    {
        DeleteTask();
        Quietly(() =>
        {
            if (RestartNote.Load(NotePath) is { Continue: true } note)
            {
                (note with { Continue = false }).Save(NotePath);
            }
        });
    }

    /// <summary>At every start, also one that shows something else: the app must not open by itself a second time.</summary>
    public static void DeleteTask() => Quietly(() => ScheduledTask.Delete(CheckTask.Folder, RestartTask.Name));

    /// <summary>
    /// What was done before the restart, once; null when there was none, or Windows was not restarted yet (then a restart
    /// that was clicked did not happen).
    /// </summary>
    public static RestartSummary? Take()
    {
        DeleteTask();
        RestartSummary? summary = null;
        Quietly(() =>
        {
            string path = NotePath;
            if (RestartNote.Load(path) is not { } note)
            {
                File.Delete(path);
            }
            else if (note.Session == WindowsSession.Read())
            {
                Cancel();
            }
            else
            {
                string? user = null;
                Quietly(() => user = ShellUser.Sid());
                File.Delete(path);
                var entries = Entries(HistoryFile.TryOpen(out _)?.Current ?? InstallHistory.Empty, note.Session);
                summary = entries.Count == 0 ? null : new RestartSummary(entries, note with { Continue = note.MayContinue(DateTimeOffset.Now, user, RestartTask.Lifetime) });
            }
        });
        return summary;
    }

    /// <summary>The note of a restart that has not happened yet.</summary>
    private static RestartNote? Pending() => RestartNote.Load(NotePath) is { } note && note.Session == WindowsSession.Read() ? note : null;

    /// <summary>All entries of the runs in which something needed a restart of the Windows with that mark.</summary>
    internal static IReadOnlyList<HistoryEntry> Entries(InstallHistory history, string session)
    {
        var runs = history.Entries.Where(e => e.Session == session).Select(e => e.Run ?? e.Id).ToHashSet(StringComparer.Ordinal);
        return [.. history.Entries.Where(e => runs.Contains(e.Run ?? e.Id))];
    }

    private static void Quietly(Action work)
    {
        try
        {
            work();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ScheduledTaskException or ArgumentException)
        {
        }
    }
}
