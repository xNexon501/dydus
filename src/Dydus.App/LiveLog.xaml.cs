using Dydus.Core.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>Asks the main window to open the Logs tab with one log selected.</summary>
internal static class LogsLink
{
    public static event EventHandler<string>? Requested;

    public static void Show(string path) => Requested?.Invoke(null, path);
}

/// <summary>
/// Shows a run's log lines as they come (the same lines its log file gets), so the user can see what is being
/// downloaded, checked and installed; once the log is saved, "Show log" opens the file on the Logs tab.
/// </summary>
public sealed partial class LiveLog : UserControl
{
    private RunLog? _log;
    private int _refreshQueued;

    public LiveLog() => InitializeComponent();

    /// <summary>Shows <paramref name="log"/> from now on, in place of the run shown before.</summary>
    internal void Attach(RunLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        Detach();
        _log = log;
        log.Changed += OnChanged;
        log.Saved += OnSaved;
        ShowLogButton.Visibility = log.Path is null ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    /// <summary>
    /// Stops following the log; the lines shown stay. WHY: a check's log keeps growing after its screen is hidden
    /// (background catalog rounds), and a hidden control must not keep rebuilding its text.
    /// </summary>
    internal void Detach()
    {
        if (_log is { } previous)
        {
            previous.Changed -= OnChanged;
            previous.Saved -= OnSaved;
            _log = null;
        }
    }

    /// <summary>
    /// Lines come from worker threads too. WHY one queued refresh at a time: a download or a catalog round adds lines
    /// quickly, and re-setting the whole text for each of them would keep the UI thread busy.
    /// </summary>
    private void OnChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0)
        {
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, Refresh);
        }
    }

    private void OnSaved(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        if (ReferenceEquals(sender, _log))
        {
            ShowLogButton.Visibility = Visibility.Visible;
        }
    });

    private void Refresh()
    {
        Interlocked.Exchange(ref _refreshQueued, 0);
        if (_log is not { } log)
        {
            // Detached after this refresh was queued: the text shown stays.
            return;
        }

        LogText.Text = log.Text;
        if (DetailsExpander.IsExpanded)
        {
            ScrollToEnd();
        }
    }

    private void OnExpanding(Expander sender, ExpanderExpandingEventArgs args) => ScrollToEnd();

    /// <summary>WHY deferred: the new text's height is known only after the next layout pass.</summary>
    private void ScrollToEnd() =>
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, disableAnimation: true));

    private void OnShowLogClick(object sender, RoutedEventArgs e)
    {
        if (_log?.Path is { } path)
        {
            LogsLink.Show(path);
        }
    }
}
