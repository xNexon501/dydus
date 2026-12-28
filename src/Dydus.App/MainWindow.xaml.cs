using System.Runtime.InteropServices;
using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace Dydus.App;

public sealed partial class MainWindow : Window
{
    private bool _askingToClose;
    private bool _driversRan;
    private bool _driversDone;
    private bool _gpuRan;
    private bool _gpuDone;

    /// <summary>Another tab was opened by the click that is being handled.</summary>
    private bool _switching;

    /// <summary>The scaling the smallest window size was last set for.</summary>
    private double _limitedScale;

    // Null until the page was needed for the first time.
    private GpuPage? _gpu;
    private HistoryPage? _history;
    private ToolsPage? _tools;
    private LogsPage? _logs;
    private SettingsPage? _settings;
    private AboutPage? _about;

    public MainWindow()
    {
        InitializeComponent();

        // WHY: the system title bar is replaced by the TitleBar control, so the Mica backdrop and the menu's toggle
        // button reach the top edge of the window. The caption buttons (minimize, maximize, close) stay the system's.
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        MoveToStart();
        ((FrameworkElement)Content).Loaded += (_, _) =>
        {
            LimitSize();
            Content.XamlRoot.Changed += (_, _) => LimitSize();
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            AppLogs.WindowShown(process.StartTime);
        };
        AppWindow.SetIcon(Path.Combine(PortableFiles.AppFolder, "Assets", "dydus.ico"));
        AppWindow.Closing += OnClosing;
        foreach (var (item, text) in new[] { (DriversItem, DriversText.Text), (GpuItem, GpuText.Text) })
        {
            // WHY: the menu takes an item's name and its tooltip in the narrow menu from a plain text content only.
            AutomationProperties.SetName(item, text);
            Navigation.PaneOpened += (_, _) => ToolTipService.SetToolTip(item, null);
            Navigation.PaneClosed += (_, _) => ToolTipService.SetToolTip(item, text);
        }

        DriversView.MakeGraphics = () => GpuView;
        DriversView.OpenGpuTabRequested += (_, _) => Navigation.SelectedItem = GpuItem;
        DriversView.OpenOfflineToolRequested += (_, _) =>
        {
            Navigation.SelectedItem = ToolsItem;
            ToolsView.OpenOffline();
        };
        DriversView.OpenCleanupRequested += (_, _) =>
        {
            Navigation.SelectedItem = ToolsItem;
            ToolsView.OpenCleanup();
        };
        DriversView.OpenSettingsRequested += (_, _) => Navigation.SelectedItem = Navigation.SettingsItem;
        DriversView.RestoreRequested += (_, entryId) =>
        {
            Navigation.SelectedItem = HistoryItem;
            HistoryView.Restore(entryId);
        };
        LogsLink.Requested += (_, path) =>
        {
            LogsView.Select(path);
            if (ReferenceEquals(Navigation.SelectedItem, LogsItem))
            {
                LogsView.Load();
            }
            else
            {
                // Selecting the tab loads it (see OnNavigationSelectionChanged).
                Navigation.SelectedItem = LogsItem;
            }
        };
        AppConfig.Changed += (_, _) =>
        {
            // WHY: the settings are changed on other tabs too (a device is ignored), and it is this page that gives every change to the
            // background check. Once it is made it hears of them itself.
            if (_settings is null)
            {
                SettingsView.SyncBackgroundCopy();
            }
        };
        Activity.Changed += (_, _) =>
        {
            ShowRuns();

            // Deferred: the run that just ended still updates its summary in the same call.
            if (Activity.CloseWhenDone && !Activity.Busy)
            {
                DispatcherQueue.TryEnqueue(Close);
            }
        };
    }

    private GpuPage GpuView => _gpu ??= Add(new GpuPage(), page =>
    {
        DriversView.Graphics = page;
        page.OpenHistoryRequested += (_, _) => Navigation.SelectedItem = HistoryItem;
        page.Changed += (_, _) =>
        {
            DriversView.RebuildList();
            ShowRuns();
        };
    });

    private HistoryPage HistoryView => _history ??= Add(new HistoryPage(), page =>
    {
        page.RolledBack += (_, outcome) =>
        {
            _gpu?.OnRolledBack(outcome.Entry);
            DriversView.OnRolledBack(outcome);
        };
        page.OptionUndone += (_, _) => _gpu?.OnOptionUndone();
    });

    private ToolsPage ToolsView => _tools ??= Add(new ToolsPage(), page =>
    {
        page.CanOpenFolder = () => DriversView.CanOpenFolder && !Activity.Busy;
        page.OpenOfflineFolderRequested += (_, folder) =>
        {
            Navigation.SelectedItem = DriversItem;
            DriversView.OpenOfflineFolder(folder);
        };
        page.OpenBackupRequested += (_, backup) =>
        {
            Navigation.SelectedItem = DriversItem;
            DriversView.OpenBackup(backup.Folder, backup.HasOlder);
        };
    });

    private LogsPage LogsView => _logs ??= Add(new LogsPage());

    private SettingsPage SettingsView => _settings ??= Add(new SettingsPage(), page => page.KeepOutChanged += (_, _) => DriversView.ShowOlderBar());

    private AboutPage AboutView => _about ??= Add(new AboutPage());

    /// <summary>Puts a new page into the window, hidden: some are needed before their tab is opened.</summary>
    private T Add<T>(T page, Action<T>? connect = null)
        where T : Page
    {
        page.Visibility = Visibility.Collapsed;
        connect?.Invoke(page);
        Pages.Children.Add(page);
        return page;
    }

    private void OnPagesSizeChanged(object sender, SizeChangedEventArgs e) => RowLayout.Current.SetWidth(e.NewSize.Width);

    /// <summary>
    /// The menu shows an install that runs on another tab (a ring), one that ended there (a dot until the tab is opened),
    /// and a graphics card that waits for its driver (a dot).
    /// </summary>
    private void ShowRuns()
    {
        bool gpuRuns = _gpu is { IsRunning: true };
        bool driversRun = Activity.Updating && !gpuRuns;
        _driversDone = DriversView.Visibility != Visibility.Visible && (_driversDone || (_driversRan && !driversRun));
        _gpuDone = _gpu is not { Visibility: Visibility.Visible } && (_gpuDone || (_gpuRan && !gpuRuns));
        _driversRan = driversRun;
        _gpuRan = gpuRuns;
        DriversRing.IsActive = driversRun;
        GpuRing.IsActive = gpuRuns;
        ShowDot(DriversItem, _driversDone && !driversRun);
        ShowDot(GpuItem, (_gpuDone || _gpu is { HasWaiting: true }) && !gpuRuns);
    }

    private static void ShowDot(NavigationViewItem item, bool show)
    {
        if (show != item.InfoBadge is not null)
        {
            item.InfoBadge = show ? new InfoBadge() : null;
        }
    }

    private void MoveToStart()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var start = StartWindow.Fit(
            AppWindow.Position.X,
            AppWindow.Position.Y,
            new PixelRect(area.X, area.Y, area.Width, area.Height),
            AppStart.ScaleOf(WinRT.Interop.WindowNative.GetWindowHandle(this)));
        AppWindow.MoveAndResize(new RectInt32(start.X, start.Y, start.Width, start.Height));
    }

    /// <summary>
    /// Keeps the window from getting smaller than its pages fit. WHY again when the XAML root changes: the limit is in
    /// physical pixels, so it changes with the scaling of the screen the window is on.
    /// </summary>
    private void LimitSize()
    {
        double scale = Content.XamlRoot.RasterizationScale;
        if (scale == _limitedScale || AppWindow.Presenter is not OverlappedPresenter presenter)
        {
            return;
        }

        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var (width, height) = StartWindow.Minimum(new PixelRect(area.X, area.Y, area.Width, area.Height), scale);
        presenter.PreferredMinimumWidth = width;
        presenter.PreferredMinimumHeight = height;
        _limitedScale = scale;
    }

    /// <summary>
    /// A start from a notification: opens the tab it is about and starts its check (the click on the notification was the
    /// user's click). Not while a question is open, and no driver check while anything runs: the window is then only shown.
    /// </summary>
    internal void OpenFromNotification(StartRequest request)
    {
        if (Dialogs.AnyOpen)
        {
            return;
        }

        if (request == StartRequest.AppUpdate)
        {
            Navigation.SelectedItem = AboutItem;
            AboutView.OfferUpdate();
            return;
        }

        if (Activity.Busy || DriversView.IsChecking || _gpu is { IsChecking: true } or { IsRunning: true })
        {
            return;
        }

        if (request == StartRequest.Drivers)
        {
            Navigation.SelectedItem = DriversItem;
            DriversView.CheckFromNotification();
        }
        else
        {
            Navigation.SelectedItem = GpuItem;
            GpuView.CheckFromNotification();
        }
    }

    internal void ShowAppUpdated(AppUpdateOutcome outcome) => DriversView.ShowAppUpdated(outcome);

    /// <summary>Not when the user has already started something: their click comes first.</summary>
    internal void ShowAfterRestart(RestartSummary summary)
    {
        if (!Activity.Busy && !Dialogs.AnyOpen && ReferenceEquals(Navigation.SelectedItem, DriversItem))
        {
            DriversView.ShowAfterRestart(summary);
        }
    }

    /// <summary>DYDUŚ was started again while this window is open: show it, and do what a notification asks for.</summary>
    internal void OnStartedAgain(StartRequest? request)
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        Activate();
        if (request is { } open)
        {
            OpenFromNotification(open);
        }
    }

    private void OnPaneToggleRequested(TitleBar sender, object args) => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;

    /// <summary>A click on "Tools" while that tab is open: back from a tool to the tiles.</summary>
    private void OnNavigationItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (!_switching && ReferenceEquals(args.InvokedItemContainer, ToolsItem) && _tools is { Visibility: Visibility.Visible } tools)
        {
            tools.ShowTiles();
        }
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        bool settings = args.IsSettingsSelected;
        bool history = !settings && ReferenceEquals(args.SelectedItem, HistoryItem);
        bool gpu = !settings && ReferenceEquals(args.SelectedItem, GpuItem);
        bool about = !settings && ReferenceEquals(args.SelectedItem, AboutItem);
        bool tools = !settings && ReferenceEquals(args.SelectedItem, ToolsItem);
        bool logs = !settings && ReferenceEquals(args.SelectedItem, LogsItem);
        if (_tools is { Visibility: Visibility.Visible } seen)
        {
            seen.CloseSeenResults();
        }

        // WHY until the next turn: the menu raises ItemInvoked for the same click.
        _switching = true;
        DispatcherQueue.TryEnqueue(() => _switching = false);
        Page open = settings ? SettingsView : history ? HistoryView : gpu ? GpuView : about ? AboutView : tools ? ToolsView : logs ? LogsView : DriversView;
        foreach (var page in Pages.Children)
        {
            page.Visibility = ReferenceEquals(page, open) ? Visibility.Visible : Visibility.Collapsed;
        }

        ShowRuns();
        if (history)
        {
            HistoryView.Reload();
        }
        else if (settings)
        {
            SettingsView.Open();
        }
        else if (about)
        {
            AboutView.Load();
        }
        else if (tools)
        {
            ToolsView.Load();
        }
        else if (logs)
        {
            LogsView.Load();
        }
    }

    /// <summary>
    /// Closing while drivers are being installed. WHY not just end the process: an install cut off in the middle
    /// leaves the device half updated and its history entry unwritten. A scan or check holds nothing and may end.
    /// </summary>
    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!Activity.Busy)
        {
            if (DriversView.StopAcerPackCheck() is { } stopping)
            {
                // Closes again once the check has cleaned up; then no check runs.
                args.Cancel = true;
                await stopping;
                Close();
                return;
            }

            if (_tools?.StopFolderStep() is { } stoppingFolder)
            {
                // WHY wait: a package or a driver backup half written to the folder is removed when it stops.
                args.Cancel = true;
                await stoppingFolder;
                Close();
                return;
            }

            // WHY: a checked Acer driver pack keeps its unpacked drivers in the work folder until it is discarded.
            DriversView.DiscardAcerPack();
            return;
        }

        args.Cancel = true;
        if (Activity.CloseWhenDone || _askingToClose)
        {
            return;
        }

        if (Activity.Restoring || Activity.Fixing)
        {
            // One install or device fix that can't be stopped halfway: wait for it, then close.
            Activity.CloseWhenDone = true;
            _history?.ShowClosingNote();
            _tools?.ShowClosingNote();
            return;
        }

        if (Dialogs.AnyOpen)
        {
            // A question of the run is open (e.g. System Restore off); it has to be answered first.
            return;
        }

        var dialog = Dialogs.Create(
            Content.XamlRoot,
            Strings.Get("Close_Title"),
            Dialogs.Text(Strings.Get("Close_Body")),
            primary: Strings.Get("Close_Stop"),
            secondary: null,
            close: Strings.Get("Close_KeepRunning"));
        dialog.DefaultButton = ContentDialogButton.Close;
        _askingToClose = true;
        ContentDialogResult result;
        try
        {
            result = await Dialogs.ShowAsync(dialog);
        }
        catch (COMException)
        {
            // Another dialog opened at the same moment; the user can close again after answering it.
            return;
        }
        finally
        {
            _askingToClose = false;
        }

        if (result != ContentDialogResult.Primary)
        {
            return;
        }

        Activity.CloseWhenDone = true;
        if (Activity.Busy)
        {
            if (_gpu is { IsRunning: true } card)
            {
                card.StopUpdate();
            }
            else
            {
                DriversView.StopUpdate();
            }
        }
        else
        {
            // The run ended while the question was open.
            Close();
        }
    }
}
