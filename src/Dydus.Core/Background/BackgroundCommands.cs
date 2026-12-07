namespace Dydus.Core.Background;

/// <summary>The programs of the background check and the fixed arguments they start each other with.</summary>
public static class BackgroundCommands
{
    /// <summary>The notifier: runs the check as the user and shows the notifications. Ships next to the app.</summary>
    public const string NotifierFileName = "dydus-notifier.exe";

    /// <summary>The app, started by "Install now" (it asks for admin rights itself).</summary>
    public const string AppFileName = "Dydus.exe";

    /// <summary>
    /// "Install now": the app runs its own check and checks the notified updates in its results. Followed by
    /// <see cref="Drivers"/> or <see cref="GraphicsCard"/>, the tab to show.
    /// </summary>
    public const string InstallFound = "--install-found";

    public const string Drivers = "drivers";

    public const string GraphicsCard = "graphics-card";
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
