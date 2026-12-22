namespace Dydus.Core.Background;

/// <summary>The programs of the background check and the fixed arguments they start each other with.</summary>
public static class BackgroundCommands
{
    /// <summary>The notifier: runs the check as the user and shows the notifications. Ships next to the app.</summary>
    public const string NotifierFileName = "dydus-notifier.exe";

    /// <summary>The app, started by "Show updates" (it asks for admin rights itself).</summary>
    public const string AppFileName = "Dydus.exe";

    /// <summary>
    /// "Show updates": the app runs its own check and checks the notified updates in its results. Followed by
    /// <see cref="Drivers"/> or <see cref="GraphicsCard"/>, the tab to show.
    /// </summary>
    public const string InstallFound = "--install-found";

    public const string Drivers = "drivers";

    public const string GraphicsCard = "graphics-card";

    /// <summary>A click on the notification about a new DYDUŚ: the app looks for it itself and asks whether to update.</summary>
    public const string UpdateApp = "--update-app";

    /// <summary>
    /// The CLI's folder inside the installed app's folder. WHY a folder of its own: <c>dydus.exe</c> (CLI) and
    /// <c>Dydus.exe</c> (app) are the same file name on Windows, so they can't share one folder.
    /// </summary>
    public const string CliFolderName = "cli";

    /// <summary>
    /// The notifier for a program in <paramref name="programFolder"/>: next to it, or one folder up when that folder is
    /// <see cref="CliFolderName"/> (the installed CLI), so the CLI turns the check on with the app's notifier.
    /// </summary>
    public static string NotifierPathFor(string programFolder)
    {
        ArgumentNullException.ThrowIfNull(programFolder);
        string folder = programFolder.TrimEnd('\\', '/');
        if (string.Equals(WindowsPath.FileName(folder), CliFolderName, StringComparison.OrdinalIgnoreCase))
        {
            int separator = folder.LastIndexOfAny(['\\', '/']);
            if (separator > 0)
            {
                // A drive root keeps its separator: "C:" alone would mean the current folder on drive C.
                folder = folder[separator - 1] == ':' ? folder[..(separator + 1)] : folder[..separator];
            }
        }

        return WindowsPath.Combine(folder, NotifierFileName);
    }

    /// <summary>
    /// Reads the app's command line arguments (without the program name): exactly <see cref="InstallFound"/> and
    /// one of the two tab words, or <see cref="UpdateApp"/> alone, else null (a normal start). WHY this strict: anything that
    /// starts the app can pass arguments, and these start a check without another click. WHY no version in it: the app offers
    /// what GitHub says, not what a command line says.
    /// </summary>
    public static StartRequest? ParseAppArguments(IReadOnlyList<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        return arguments switch
        {
            [InstallFound, Drivers] => StartRequest.Drivers,
            [InstallFound, GraphicsCard] => StartRequest.GraphicsCard,
            [UpdateApp] => StartRequest.AppUpdate,
            _ => null,
        };
    }
}

/// <summary>What a click on a notification starts the app for.</summary>
public enum StartRequest
{
    /// <summary>"Show updates": the check on the Drivers tab.</summary>
    Drivers,

    /// <summary>The same on the Graphics card tab.</summary>
    GraphicsCard,

    /// <summary>The question whether to update DYDUŚ itself.</summary>
    AppUpdate,
}

/// <summary>Which rows "Show updates" ticks in the app's own check results.</summary>
public static class FoundSelection
{
    /// <summary>
    /// The tick of every offered device (instance ID to ticked): ticked when the last background check notified an
    /// update for it AND the app ticks that row by default under the current settings (an ignored update or a
    /// storage controller with the storage switch off stays unticked, whatever the file says). Matched by device only,
    /// not by version: the notification shows device names only, and the confirm dialog shows the version that will
    /// be installed. Null when nothing was notified for drivers (unreadable or empty file): the rows then keep their
    /// normal default ticks. WHY only ticks, and only default ones: the found list is a file the user (and anything
    /// running as the user) can write, and the app runs elevated; it can never add a row, nor tick one the app would
    /// leave for the user to choose.
    /// </summary>
    /// <param name="offered">Each offered row's device and whether the app ticks it by default.</param>
    public static IReadOnlyDictionary<string, bool>? Ticks(IEnumerable<FoundUpdate> found, IEnumerable<(string InstanceId, bool TickedByDefault)> offered)
    {
        ArgumentNullException.ThrowIfNull(found);
        ArgumentNullException.ThrowIfNull(offered);
        var updates = found.ToList();
        if (!updates.Any(u => u.Kind == FoundKind.Driver))
        {
            return null;
        }

        var notified = updates.Select(u => u.DeviceInstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var ticks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, byDefault) in offered)
        {
            ticks[id] = byDefault && notified.Contains(id);
        }

        return ticks;
    }
}

/// <summary>The notifier's exit codes; Task Scheduler shows the last one as the task's result.</summary>
public enum NotifierExit
{
    Ok = 0,
    Failed = 1,
    BadArguments = 2,

    /// <summary>Started elevated: Windows shows no notifications from an elevated process.</summary>
    Elevated = 3,
}

/// <summary>What the background check's last run ended with, for Settings.</summary>
public enum LastCheckResult
{
    NeverRun,
    Running,
    Ok,
    Failed,

    /// <summary>Task Scheduler started it with admin rights (UAC turned off?), so it showed nothing.</summary>
    Elevated,

    /// <summary>Another exit code or Task Scheduler error (e.g. the notifier was missing).</summary>
    Other,
}

public static class LastCheck
{
    /// <summary>SCHED_S_TASK_HAS_NOT_RUN.</summary>
    private const int HasNotRun = 0x00041303;

    /// <summary>SCHED_S_TASK_RUNNING.</summary>
    private const int Running = 0x00041301;

    /// <summary>Reads the task's last result: the notifier's exit code or a Task Scheduler status.</summary>
    public static LastCheckResult Classify(int lastResult) => lastResult switch
    {
        HasNotRun => LastCheckResult.NeverRun,
        Running => LastCheckResult.Running,
        (int)NotifierExit.Ok => LastCheckResult.Ok,
        (int)NotifierExit.Failed => LastCheckResult.Failed,
        (int)NotifierExit.Elevated => LastCheckResult.Elevated,
        _ => LastCheckResult.Other,
    };
}
