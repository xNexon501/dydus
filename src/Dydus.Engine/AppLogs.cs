using Dydus.Core;
using Dydus.Core.Logging;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// The app's logs: each operation's log and the crash files in the admin-only <c>%ProgramData%\Dydus\logs</c>, and
/// the background notifier's crash files in the user's profile.
/// </summary>
public static class AppLogs
{
    /// <summary>
    /// The admin-only logs folder. WHY there: the elevated app writes these files, and an elevated write into a folder
    /// a standard user can change could be redirected by a planted link.
    /// </summary>
#if DEBUG
    public static string Folder => PreviewFolder ?? SecureDirectory.Ensure("logs").FullName;

    /// <summary>Where the app's preview mode (development builds only, made-up results) keeps its logs.</summary>
    internal static string? PreviewFolder { get; set; }
#else
    public static string Folder => SecureDirectory.Ensure("logs").FullName;
#endif

    /// <summary>Saves <paramref name="log"/> (again, when it was saved before). Never throws; null when it could not be saved.</summary>
    public static string? Save(RunLog log, LogResult result, string summary)
    {
        ArgumentNullException.ThrowIfNull(log);
        foreach (string repair in SecureDirectory.TakeRepairs())
        {
            log.Line(repair);
        }

        return LogFiles.Write(() => Folder, log, result, summary, DateTimeOffset.UtcNow, ProductInfo.Version, Environment.OSVersion.Version.ToString());
    }

    /// <summary>Ends an update run's log with how it ended and saves it.</summary>
    public static string? Save(RunLog log, UpdateOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(log);
        var (result, summary) = LogLines.Outcome(outcome);
        log.Line($"Done: {summary}");
        return Save(log, result, summary);
    }

    /// <summary>Ends a log with an error that stopped the operation and saves it.</summary>
    public static string? SaveFailure(RunLog log, string error)
    {
        ArgumentNullException.ThrowIfNull(log);
        log.Line($"Failed: {error}");
        return Save(log, LogResult.Failed, error);
    }

    /// <summary>
    /// Every log and crash file, newest first. The notifier's files are listed as the logged-on user (see
    /// <see cref="UserProfile"/>); when that is not possible they are left out.
    /// </summary>
    /// <exception cref="IOException">The app's logs folder can't be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The app's logs folder can't be opened or isn't trusted.</exception>
    public static IReadOnlyList<LogFile> List()
    {
        var files = new List<LogFile>(LogFiles.List(Folder, fromNotifier: false));
        try
        {
            files.AddRange(UserProfile.Run(() => LogFiles.List(BackgroundFiles.NotifierLogs, fromNotifier: true)).Where(f => f.Kind == LogKind.Crash));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // No shell of this user (e.g. "Run as different user"), or the folder can't be read: the app's own logs still show.
        }

        return [.. files.OrderByDescending(f => f.Time)];
    }

    /// <summary>The app's own logs, to find the one of a run in the history (<see cref="LogFiles.OfRun"/>). None when the folder can't be read.</summary>
    public static IReadOnlyList<LogFile> OwnLogs()
    {
        try
        {
            return LogFiles.List(Folder, fromNotifier: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>A log's text (cut at <see cref="LogFiles.MaxReadBytes"/>). A notifier file is read as the logged-on user.</summary>
    /// <exception cref="IOException">The file can't be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file can't be opened.</exception>
    public static string Read(LogFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.FromNotifier ? UserProfile.Run(() => LogFiles.Read(file.Path)) : LogFiles.Read(file.Path);
    }
}
