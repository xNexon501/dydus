using Dydus.Core;
using Dydus.Windows;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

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

        // The app runs elevated: its files in the user's profile are read and written as the logged-on user.
        UserProfile.UseRunner(ShellUser.Run);

        // WHY here: the override must be set before any resource loads, and an unpackaged app has to set it on every
        // launch (Windows keeps it only for packaged apps). It also switches WinUI's own control strings.
        AppConfig.Load();
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = AppConfig.LanguageTag(AppConfig.Settings.Language);

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(callback =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }

    /// <summary>
    /// A crash file in <c>%ProgramData%\Dydus\logs</c>. WHY that folder: the app runs elevated, and an elevated process
    /// must not write into a folder a standard user can change (a planted link would redirect the write).
    /// </summary>
    internal static void WriteCrashLog(Exception exception) =>
        CrashLog.Write(() => SecureDirectory.Ensure("logs").FullName, exception, "Dydus");
}
