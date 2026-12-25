using Dydus.Core.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace Dydus.App;

/// <summary>Asks the main window to open the Logs tab with one log selected.</summary>
internal static class LogsLink
{
    public static event EventHandler<string>? Requested;

    public static void Show(string path) => Requested?.Invoke(null, path);
}

/// <summary>Writes log lines into a text block: the time in a column of its own, addresses quieter than the rest.</summary>
internal static class LogParagraphs
{
    /// <summary>Room for the time, so that the second line of a long text starts under the first.</summary>
    private const double TimeWidth = 59;

    public static void Add(RichTextBlock block, IEnumerable<string> lines)
    {
        foreach (string line in lines)
        {
            var (time, text, tone) = LogLine.Parse(line);
            var paragraph = new Paragraph { LineHeight = 22 };
            if (time is not null)
            {
                paragraph.Margin = new Thickness(TimeWidth, 0, 0, 0);
                paragraph.TextIndent = -TimeWidth;

                // WHY two spaces: what is copied from here then looks like the line in the file.
                paragraph.Inlines.Add(new Run { Text = time + "  ", Foreground = Brush("TextFillColorTertiaryBrush") });
            }

            var run = new Run { Text = text };
            if (tone != LogTone.Normal)
            {
                run.Foreground = Brush(tone switch
                {
                    LogTone.Quiet => "TextFillColorTertiaryBrush",
                    LogTone.Found => "SystemFillColorSuccessBrush",
                    _ => "SystemFillColorCautionBrush",
                });
            }

            paragraph.Inlines.Add(run);
            block.Blocks.Add(paragraph);
        }
    }

    /// <summary>WHY looked up for each line: a run of text has no style, and a brush kept here would be the one of an earlier theme.</summary>
    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
}

/// <summary>
/// Shows a run's log lines as they come (the same lines its log file gets), so the user can see what is being
/// downloaded, checked and installed; once the log is saved, "Show log" opens the file on the Logs tab.
/// </summary>
public sealed partial class LogView : UserControl
{
    private RunLog? _log;
    private int _refreshQueued;

    /// <summary>The number of the first line shown, and of the next one to add.</summary>
    private int _first;
    private int _next;

    /// <summary>
    /// New lines pull the view down. WHY kept and not measured when lines come: the scrolling of the lines before may not have
    /// happened yet, and the view would then stop following for good.
    /// </summary>
    private bool _follow = true;

    private readonly string _title;

    public LogView()
    {
        InitializeComponent();
        _title = TitleText.Text;
        LogScroll.ViewChanged += (_, _) => _follow = LogScroll.VerticalOffset >= LogScroll.ScrollableHeight - 40;
        ActualThemeChanged += (_, _) =>
        {
            Clear();
            Refresh();
        };
    }

    /// <summary>The view is on screen. WHY it matters: lines are only laid out for somebody who looks at them.</summary>
    internal bool IsOpen => Visibility == Visibility.Visible;

    internal void Open()
    {
        Visibility = Visibility.Visible;
        _follow = true;
        Refresh();
        ScrollToEnd();
    }

    internal void Close() => Visibility = Visibility.Collapsed;

    /// <summary>Shows <paramref name="log"/> from now on, in place of the run shown before.</summary>
    internal void Attach(RunLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        Detach();
        _log = log;
        log.Changed += OnChanged;
        log.Saved += OnSaved;
        ShowLogButton.Visibility = log.Path is null ? Visibility.Collapsed : Visibility.Visible;
        TitleText.Text = _title;
        _follow = true;
        Clear();
        Refresh();
    }

    /// <summary>
    /// Stops following the log; the lines shown stay. WHY: a check's log keeps growing after its screen is hidden
    /// (background catalog rounds).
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

    private void Clear()
    {
        LogText.Blocks.Clear();
        _first = _next = 0;
    }

    /// <summary>
    /// Lines come from worker threads too. WHY one queued refresh at a time: a download or a catalog round adds lines
    /// quickly, and a refresh for each of them would keep the UI thread busy.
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

        // WHY not while hidden or detached: opening it catches up, and what is shown of an ended run stays.
        if (_log is not { } log || !IsOpen)
        {
            return;
        }

        var (lines, first, next) = log.Since(_next);
        for (; _first < first && LogText.Blocks.Count > 0; _first++)
        {
            LogText.Blocks.RemoveAt(0);
        }

        (_first, _next) = (first, next);
        LogParagraphs.Add(LogText, lines);

        // WHY not always: somebody who scrolled up to read must not be pulled down again.
        if (_follow && lines.Count > 0)
        {
            ScrollToEnd();
        }
    }

    /// <summary>WHY the layout first: until then the height is the one without the new lines.</summary>
    private void ScrollToEnd() => DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
    {
        LogScroll.UpdateLayout();
        LogScroll.ChangeView(null, LogScroll.ScrollableHeight, null, disableAnimation: true);
    });

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_log?.Text is { } text)
        {
            TitleText.Text = ClipboardText.TryCopy(text) is { } error ? $"{Strings.Get("Copy_Failed")} {error}" : _title;
        }
    }

    private void OnShowLogClick(object sender, RoutedEventArgs e)
    {
        if (_log?.Path is { } path)
        {
            LogsLink.Show(path);
        }
    }
}
