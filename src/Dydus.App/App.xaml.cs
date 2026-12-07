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
        Program.OnStartedAgain(tab => window.DispatcherQueue.TryEnqueue(() => window.OnStartedAgain(tab)));
        if (Program.StartTab is { } tab)
        {
            // Deferred: the window shows first, then the check starts in it.
            window.DispatcherQueue.TryEnqueue(() => window.CheckFromNotification(tab));
        }
    }
}
