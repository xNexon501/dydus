using System.Globalization;
using Dydus.Core;
using Dydus.Core.Background;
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

    /// <summary>When the app was started and how long its window took, for every log's header.</summary>
    private static string? _appStart;

    /// <summary>The window is there. WHY in the logs: a slow start on someone else's PC is only known from them.</summary>
    /// <param name="startedUtc">When Windows started the process; a portable app unpacks itself after that.</param>
    public static void WindowShown(DateTimeOffset startedUtc) => _appStart = string.Create(
        CultureInfo.InvariantCulture,
        $"{startedUtc.UtcDateTime:yyyy-MM-dd HH:mm:ss}, window after {RunLog.Seconds(DateTimeOffset.UtcNow - startedUtc)}");

    /// <summary>
    /// Ends <paramref name="log"/> with how long it took and saves it (again, when it was saved before). Never throws; null
    /// when it could not be saved.
    /// </summary>
    /// <param name="times">What its time went to (<see cref="RunLog.End"/>).</param>
    public static string? Save(RunLog log, LogResult result, string summary, string? times = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        foreach (string repair in SecureDirectory.TakeRepairs())
        {
            log.Line(repair);
        }

        log.End(times);
        return LogFiles.Write(() => Folder, log, result, summary, DateTimeOffset.UtcNow, ProductInfo.Version, Environment.OSVersion.Version.ToString(), _appStart);
    }

    /// <summary>Ends an update run's log with how it ended and what its time went to, and saves it.</summary>
    public static string? Save(RunLog log, UpdateOutcome outcome, RunProgress run)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(run);
        var (result, summary) = LogLines.Outcome(outcome);
        log.Line($"Done: {summary}");
        return Save(log, result, summary, LogLines.Times(run.Times()));
    }

    /// <summary>Ends a log with an error that stopped the operation and saves it.</summary>
    /// <param name="run">The update run that broke off, if it was one.</param>
    public static string? SaveFailure(RunLog log, string error, RunProgress? run = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        log.Line($"Failed: {error}");
        return Save(log, LogResult.Failed, error, run is null ? null : LogLines.Times(run.Times()));
    }

    /// <summary>
    /// Completes the log of the update or install of DYDUŚ that this start follows, if there is one. WHY by the next start: the
    /// installer works after the app has closed. Never throws.
    /// </summary>
    /// <param name="installedApp">See <see cref="AppUpdateRule.Ending"/>.</param>
    public static void CompleteSetup(bool installedApp)
    {
        try
        {
            // WHY only the newest one: an older one that was left open is not what this start follows.
            if (LogFiles.List(Folder, fromNotifier: false).FirstOrDefault(l => l.Kind is LogKind.AppUpdate or LogKind.AppInstall) is { Result: LogResult.Unfinished } log)
            {
                LogFiles.Complete(
                    log.Path,
                    installs => AppUpdateRule.Ending(log.Kind, installs, BackgroundCheck.RunningVersion, installedApp) is var (result, text)

                        // WHY not while it works: it may still bring the new version. A later start says it then.
                        && (result != LogResult.Failed || !AppInstall.StillRuns())
                        ? (result, text, result == LogResult.Failed ? WhatSetupSaid() : null)
                        : null,
                    DateTimeOffset.Now);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Stays unfinished: it still says what was done up to the start of the installer.
        }
    }

    private static string WhatSetupSaid()
    {
        try
        {
            return AppInstall.ReadSetupLog() is { } text ? "The installer's own log, shortened:\n" + text : "The installer left no log.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The installer's own log can't be read: {ex.Message}";
        }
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
