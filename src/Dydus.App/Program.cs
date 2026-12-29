using System.Globalization;
using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Core.Settings;
using Dydus.Engine;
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
        // The very first: nothing of WinUI or the Windows App SDK can be loaded before its files are there.
        try
        {
            PortableFiles.Start(typeof(Program).Assembly);
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);

            // WHY not from the string resources: reading those needs the files that could not be unpacked.
            StartError.Show(
                ProductInfo.Name,
                UiLanguage.Windows.Shown(CultureInfo.CurrentUICulture) switch
                {
                    UiLanguage.Polish => "Nie udało się rozpakować plików programu.",
                    UiLanguage.Russian => "Не удалось распаковать файлы программы.",
                    _ => "The app's files could not be unpacked.",
                } + "\n\n" + ex.Message);
            return 1;
        }

        // Application.UnhandledException (UI thread) is hooked in App's constructor.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                WriteCrashLog(ex);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) => WriteCrashLog(e.Exception);

        FullDates.Use();

        // Tells the installer to wait until this window is closed.
        RunningMarker.Hold();

        // On this STA thread the MTA CoInitializeEx inside returns RPC_E_CHANGED_MODE, which it accepts; the
        // security settings themselves are per process, not per thread.
        ComSecurityReady = RestorePoint.InitializeComSecurity();

        WinRT.ComWrappersSupport.InitializeComWrappers();
#if DEBUG
        if (!Preview.TryStart(Environment.GetCommandLineArgs()[1..]))
        {
            return 2;
        }

        if (Preview.On)
        {
            Run();
            return 0;
        }

#endif
        Request = BackgroundCommands.ParseAppArguments(Environment.GetCommandLineArgs()[1..]);
        if (RedirectToOpenWindow())
        {
            return 0;
        }

        // The app runs elevated: its files in the user's profile are read and written as the logged-on user.
        UserProfile.UseRunner(ShellUser.Run);
        GpuOptionRun.UsePackageRemover(StoreApps.Remove);

        AppConfig.Load();
        Run();
        return 0;
    }

    private static void Run()
    {
        // WHY here: the override must be set before any resource loads, and an unpackaged app has to set it on every
        // launch (Windows keeps it only for packaged apps). It also switches WinUI's own control strings.
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = AppConfig.LanguageTag(AppConfig.Settings.Language);

        Application.Start(callback =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
    }

    /// <summary>What a click on a notification started the app for, else null.</summary>
    internal static StartRequest? Request { get; private set; }

    private const string InstanceKey = "Dydus.Main";

    /// <summary>How long a second start waits for the open window to take it before opening its own.</summary>
    private static readonly TimeSpan _redirectWait = TimeSpan.FromSeconds(15);

    private static readonly Lock _startedAgainLock = new();
    private static Action<StartRequest?>? _startedAgain;
    private static bool _startPending;
    private static StartRequest? _pendingRequest;

    /// <summary>
    /// Sets what happens when DYDUŚ is started again (for a notification, or null for a normal start) while this one runs; called
    /// on a thread pool thread. A start that came before this was set (the window was still being made) is passed on
    /// at once.
    /// </summary>
    internal static void OnStartedAgain(Action<StartRequest?> handler)
    {
        bool pending;
        StartRequest? request;
        lock (_startedAgainLock)
        {
            _startedAgain = handler;
            (pending, request) = (_startPending, _pendingRequest);
            _startPending = false;
        }

        if (pending)
        {
            handler(request);
        }
    }

    private static void StartedAgain(StartRequest? request)
    {
        Action<StartRequest?>? handler;
        lock (_startedAgainLock)
        {
            handler = _startedAgain;
            if (handler is null)
            {
                _startPending = true;
                _pendingRequest = request ?? _pendingRequest;
            }
        }

        handler?.Invoke(request);
    }

    /// <summary>
    /// One DYDUŚ window per user: when one is open already, this start is handed to it (it comes to the front and, for
    /// a notification, does what was clicked) and this process ends. WHY: "Show updates" on a notification while
    /// the app is open would otherwise open a second window running a second check next to the first. True when
    /// handed over; false also when the open one did not take it (failed or no answer in time): this start then opens
    /// its own window, as before there was one window per user.
    /// </summary>
    private static bool RedirectToOpenWindow()
    {
        var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
        var main = AppInstance.FindOrRegisterForKey(InstanceKey);
        if (main.IsCurrent)
        {
            main.Activated += (_, args) => StartedAgain(RequestOf(args));
            return false;
        }

        // WHY: only the foreground process (this one, the user just started it) may bring a window to the front.
        AppStart.AllowForeground(main.ProcessId);

        // WHY another thread and a pumping wait (Microsoft Learn, app instancing): the redirect has to finish before
        // this process ends, and blocking this STA thread on it would hang the call. A wait on an STA thread pumps.
        var redirect = Task.Run(() => main.RedirectActivationToAsync(activation).AsTask());
        ((IAsyncResult)redirect).AsyncWaitHandle.WaitOne(_redirectWait);
        return redirect.IsCompletedSuccessfully;
    }

    /// <summary>What a start handed over from another process asks for.</summary>
    private static StartRequest? RequestOf(AppActivationArguments args)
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
    internal static void WriteCrashLog(Exception exception)
    {
#if DEBUG
        // WHY: the preview runs without admin rights, so it can't write to that folder.
        if (!Environment.IsPrivilegedProcess)
        {
            File.WriteAllText(Path.Combine(Path.GetTempPath(), "dydus-preview-crash.txt"), exception.ToString());
            return;
        }
#endif
        CrashLog.Write(() => SecureDirectory.Ensure("logs").FullName, exception, "Dydus");
    }
}
