using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Engine;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace Dydus.Notifier;

/// <summary>The notifier's exit codes; Task Scheduler shows the last one as the task's result.</summary>
internal enum ExitCode
{
    Ok = 0,
    Failed = 1,
    BadArguments = 2,

    /// <summary>Started elevated: Windows shows no notifications from an elevated process.</summary>
    Elevated = 3,
}

/// <summary>
/// <c>dydus-notifier.exe</c>: started by the scheduled task with <c>--check</c> (check, notify, exit) and by Windows
/// when a notification is clicked (do what the click asks, exit). It has no window and never stays running.
/// </summary>
public static class Program
{
    internal const string ProcessName = "dydus-notifier";

    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                CrashLog.Write(() => BackgroundFiles.NotifierLogs, ex, ProcessName);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) => CrashLog.Write(() => BackgroundFiles.NotifierLogs, e.Exception, ProcessName);

        // WHY refuse rather than run: Windows drops notifications from an elevated process without an error, and the
        // files the notifier writes belong to the user. The task runs it with the user's limited token.
        if (Elevation.IsElevated())
        {
            return (int)ExitCode.Elevated;
        }

        var manager = AppNotificationManager.Default;

        // WHY Register for every start, and no NotificationInvoked handler: for an unpackaged app Register makes this
        // exe the COM server Windows starts for a click (seen live: "dydus-notifier.exe ----AppNotificationActivated:
        // -Embedding", activation kind AppNotification, the click's arguments in GetActivatedEventArgs). Without a
        // handler a click while a check still runs starts a new notifier too, so every click goes through one path.
        // The name and icon are what the notification's header shows (the default is the exe's file name).
        manager.Register(ProductInfo.Name, new Uri(Path.Combine(AppContext.BaseDirectory, "dydus.ico")));
        try
        {
            var activated = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activated.Kind == ExtendedActivationKind.AppNotification)
            {
                return (int)NotificationClick.Handle(((AppNotificationActivatedEventArgs)activated.Data).Arguments);
            }

            return args is [CheckTask.Argument] ? (int)CheckCommand.Run() : (int)ExitCode.BadArguments;
        }
        finally
        {
            // Docs: call it before the process ends, so a later click starts the notifier again.
            manager.Unregister();
        }
    }
}
