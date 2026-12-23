using Dydus.Core.Background;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Dydus.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();

        // Logged only: the exception stays unhandled and the app ends as before.
        UnhandledException += (_, e) => Program.WriteCrashLog(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var window = new MainWindow();
        _window = window;
        window.Activate();
#if DEBUG
        if (Preview.On)
        {
            if (Preview.Theme is { } theme && window.Content is FrameworkElement root)
            {
                root.RequestedTheme = theme;
            }

            ShowAppUpdated(window, AppUpdate.TakeOutcome());
            ShowAfterRestart(window);
            return;
        }

#endif
        Program.OnStartedAgain(request => window.DispatcherQueue.TryEnqueue(() => window.OnStartedAgain(request)));
        var outcome = AppUpdate.TakeOutcome();
        ShowAppUpdated(window, outcome);
        if (Program.Request is { } request)
        {
            // Deferred: the window shows first, then the check starts in it. WHY low: before the menu is drawn, a change of its
            // selected item leaves the first one highlighted too (seen).
            window.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => window.OpenFromNotification(request));
            _ = Task.Run(AfterRestart.DeleteTask);
        }
        else
        {
            ShowAfterRestart(window);
        }

        _ = Task.Run(() => CleanUp(outcome));
    }

    private static void ShowAppUpdated(MainWindow window, AppUpdateOutcome? outcome)
    {
        if (outcome is not null)
        {
            window.ShowAppUpdated(outcome);
        }
    }

    /// <summary>
    /// After a restart that drivers needed: what was done, and the rest when the restart was clicked in DYDUŚ. WHY read in the
    /// background: the window must not wait for it.
    /// </summary>
    private static async void ShowAfterRestart(MainWindow window)
    {
        if (await Task.Run(EngineCalls.Current.TakeRestart) is { } summary)
        {
            window.ShowAfterRestart(summary);
        }
    }

    /// <summary>
    /// Best effort, in the background: DYDUŚ's folders get their mark, the log of an update is completed, and what is no longer needed goes: the installer a
    /// portable app's "Install" or an update downloaded (it may still run, then it stays until the next start), and the old unpacked copies
    /// of the portable app, and what an interrupted run left.
    /// </summary>
    private static void CleanUp(AppUpdateOutcome? outcome)
    {
        SecureDirectory.MarkAll();

        // WHY before the downloaded installer goes: its log is next to it.
        AppLogs.CompleteSetup(outcome, AppUpdate.CanInstall);
        try
        {
            WorkCleanup.Run();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Refused: the next run says so.
        }

        try
        {
            AppInstall.DeleteDownloaded();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Next start.
        }

        try
        {
            PortableCleanup.Run();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // E.g. started as another user than the one logged on: their temporary folder is not touched.
        }
    }
}
