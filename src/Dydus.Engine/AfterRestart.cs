using Dydus.Core.Background;
using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>What was done before Windows was restarted, for the one summary after it.</summary>
/// <param name="Entries">Every entry of the runs that needed the restart.</param>
/// <param name="Note">What the user chose before the restart.</param>
public sealed record RestartSummary(IReadOnlyList<HistoryEntry> Entries, RestartNote Note);

/// <summary>
/// The restart that finishes a driver update: when the user clicks it in DYDUŚ, the app opens once after the logon and does
/// the rest; after any other restart the summary waits for its next start. Nothing stays registered. Everything here is
/// best effort: a failure costs the summary or the opening, never the restart or the start of the app.
/// </summary>
public static class AfterRestart
{
    private static string NotePath => Path.Combine(SecureDirectory.Ensure("history").FullName, "restart.json");

    /// <summary>Notes what the run that just ended left out; <see cref="HistoryFile.Add"/> has made the note when a restart is needed.</summary>
    /// <param name="leftOut">Hardware IDs of devices with an update the user did not tick.</param>
    public static void Remember(IReadOnlyCollection<string> leftOut, bool withoutRestorePoint) => Quietly(() =>
    {
        if (RestartNote.Load(NotePath) is { } note && note.Session == WindowsSession.Read())
        {
            (note with { LeftOut = [.. note.LeftOut.Union(leftOut, StringComparer.OrdinalIgnoreCase)], WithoutRestorePoint = withoutRestorePoint }).Save(NotePath);
        }
    });

    /// <summary>Right before a restart the user clicked: the app will open by itself after it. Nothing when no driver waits for one.</summary>
    /// <param name="appPath">The app's exe.</param>
    public static void Prepare(string appPath) => Quietly(() =>
    {
        if (RestartNote.Load(NotePath) is not { } note || note.Session != WindowsSession.Read())
        {
            return;
        }

        // WHY the shell's user: the app can run with another administrator's rights, and it is this user who logs on again.
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        ScheduledTask.Register(CheckTask.Folder, RestartTask.Name, RestartTask.BuildXml(explorer, appPath, ShellUser.Sid(), DateTimeOffset.Now));
        (note with { Continue = true }).Save(NotePath);
    });

    /// <summary>Windows refused the restart.</summary>
    public static void Cancel() => Quietly(() =>
    {
        ScheduledTask.Delete(CheckTask.Folder, RestartTask.Name);
        if (RestartNote.Load(NotePath) is { Continue: true } note)
        {
            (note with { Continue = false }).Save(NotePath);
        }
    });

    /// <summary>
    /// At every start: what was done before the restart, once; null when there was none, or Windows was not restarted yet
    /// (then a restart that was clicked did not happen, and the next one is an ordinary one).
    /// </summary>
    public static RestartSummary? Take()
    {
        // WHY first: whatever comes next, the app must not open by itself a second time.
        Quietly(() => ScheduledTask.Delete(CheckTask.Folder, RestartTask.Name));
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
                File.Delete(path);
                var entries = Entries(HistoryFile.TryOpen(out _)?.Current ?? InstallHistory.Empty, note.Session);
                summary = entries.Count == 0 ? null : new RestartSummary(entries, note);
            }
        });
        return summary;
    }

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
