using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Windows;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.ApplicationModel.Activation;

namespace Dydus.App;

/// <summary>
/// Own entry point instead of the one XAML generates (DISABLE_XAML_GENERATED_MAIN), for one reason: System Restore
/// needs process-wide COM security, and COM security can only be set before anything in the process uses COM,
/// which WinUI does as soon as it starts.
/// </summary>
public static class Program
{
    /// <summary>False when COM security was already set; creating a restore point may then fail.</summary>
    internal static bool ComSecurityReady { get; private set; }

    [STAThread]
    private static int Main()
    {
        // Application.UnhandledException (UI thread) is hooked in App's constructor.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                WriteCrashLog(ex);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) => WriteCrashLog(e.Exception);

        // On this STA thread the MTA CoInitializeEx inside returns RPC_E_CHANGED_MODE, which it accepts; the
        // security settings themselves are per process, not per thread.
        ComSecurityReady = RestorePoint.InitializeComSecurity();

        WinRT.ComWrappersSupport.InitializeComWrappers();
        StartTab = BackgroundCommands.ParseAppArguments(Environment.GetCommandLineArgs()[1..]);
        if (RedirectToOpenWindow())
        {
            return 0;
        }

        // The app runs elevated: its files in the user's profile are read and written as the logged-on user.
        UserProfile.UseRunner(ShellUser.Run);

        // WHY here: the override must be set before any resource loads, and an unpackaged app has to set it on every
        // launch (Windows keeps it only for packaged apps). It also switches WinUI's own control strings.
        AppConfig.Load();
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = AppConfig.LanguageTag(AppConfig.Settings.Language);

        Application.Start(callback =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }

    /// <summary>The tab of a start with <c>--install-found</c> (a click on "Install now" in a notification), else null.</summary>
    internal static InstallFoundTab? StartTab { get; private set; }

    /// <summary>
    /// DYDUŚ was started again (with that tab, or null for a normal start) while this one runs. Raised on a thread pool
    /// thread.
    /// </summary>
    internal static event Action<InstallFoundTab?>? StartedAgain;

    private const string InstanceKey = "Dydus.Main";

    /// <summary>
    /// One DYDUŚ window per user: when one is open already, this start is handed to it (it comes to the front and, for
    /// <c>--install-found</c>, starts the check) and this process ends. WHY: "Install now" on a notification while
    /// the app is open would otherwise open a second window running a second check next to the first. True when
    /// handed over.
    /// </summary>
    private static bool RedirectToOpenWindow()
    {
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        var main = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (main.IsCurrent)
        {
            main.Activated += (_, args) => StartedAgain?.Invoke(TabOf(args));
            return false;
        }

        // WHY: only the foreground process (this one, the user just started it) may bring a window to the front.
        AppStart.AllowForeground(main.ProcessId);

        // WHY another thread and a pumping wait (Microsoft Learn, app instancing): the redirect has to finish before
        // this process ends, and blocking this STA thread on it would hang the call. WaitOne on an STA thread pumps.
        using var done = new ManualResetEvent(false);
        Task.Run(() =>
        {
            try
            {
                main.RedirectActivationToAsync(activation).AsTask().Wait();
            }
            finally
            {
                done.Set();
            }
        });
        done.WaitOne();
        return true;
    }

    /// <summary>The tab a start handed over from another process asks for.</summary>
    private static InstallFoundTab? TabOf(AppActivationArguments args)
    {
        if (args.Kind != ExtendedActivationKind.Launch || args.Data is not ILaunchActivatedEventArgs launch)
        {
            return null;
        }

        // WHY skip the first part: for this unpackaged app, Arguments is the whole command line, the program's path
        // first (seen live; Microsoft Learn doesn't say).
        var parts = AppStart.SplitCommandLine(launch.Arguments);
        return parts.Count > 0 ? BackgroundCommands.ParseAppArguments([.. parts.Skip(1)]) : null;
    }

    /// <summary>
    /// A crash file in <c>%ProgramData%\Dydus\logs</c>. WHY that folder: the app runs elevated, and an elevated process
    /// must not write into a folder a standard user can change (a planted link would redirect the write).
    /// </summary>
    internal static void WriteCrashLog(Exception exception) =>
        CrashLog.Write(() => SecureDirectory.Ensure("logs").FullName, exception, "Dydus");
}
