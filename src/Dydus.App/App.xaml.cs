using Microsoft.UI.Xaml;

namespace Dydus.App;

public partial class App : Application
{
    private Window? _window;

    public App()
    {
        InitializeComponent();

        // Logged only: the exception stays unhandled and the app ends as before.
        UnhandledException += (_, e) => Program.WriteCrashLog(e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
