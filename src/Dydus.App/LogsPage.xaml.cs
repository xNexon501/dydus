using System.Globalization;
using Dydus.Core.Logging;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>One line of the logs list: when, what, how it ended.</summary>
public sealed class LogRow(LogFile file)
{
    public LogFile File { get; } = file;

    public string Time { get; } = file.Time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    public string Kind { get; } = Strings.Get(file.Kind switch
    {
        LogKind.Check => "Log_Check",
        LogKind.GraphicsCheck => "Log_GraphicsCheck",
        LogKind.Update => "Log_Update",
        LogKind.GraphicsUpdate => "Log_GraphicsUpdate",
        LogKind.Rollback => "Log_Rollback",
        LogKind.Cleanup => "Log_Cleanup",
        LogKind.Fix => "Log_Fix",
        LogKind.OfflineDownload => "Log_OfflineDownload",
        LogKind.Backup => "Log_Backup",
        _ => file.FromNotifier ? "Log_CrashNotifier" : "Log_Crash",
    });

    public string Result { get; } = file.Result switch
    {
        LogResult.Succeeded => Strings.Get("Log_Succeeded"),
        LogResult.Failed => Strings.Get("Log_Failed"),
        LogResult.Partly => Strings.Get("Log_Partly"),
        LogResult.Cancelled => Strings.Get("Log_Cancelled"),
        _ => "",
    };

    public string ResultSuffix => Result.Length > 0 ? $" - {Result}" : "";

    /// <summary>WHY: a list item's name for screen readers; without it they read the class name.</summary>
    public override string ToString() => Result.Length > 0 ? $"{Kind}, {Time}, {Result}" : $"{Kind}, {Time}";
}

/// <summary>
/// The Logs tab: every check, update, rollback, cleanup, device fix and crash report kept on this PC, and the text of
/// the selected one. Local files only; nothing is sent anywhere.
/// </summary>
public sealed partial class LogsPage : Page
{
    /// <summary>Below this width the list goes above the log's text instead of beside it.</summary>
    private const double NarrowWidth = 760;

    private bool _loading;
    private bool _loadAgain;
    private int _shown;
    private string? _text;
    private string? _select;

    public LogsPage() => InitializeComponent();

    /// <summary>The next <see cref="Load"/> selects this log (a run's "Show log").</summary>
    internal void Select(string path) => _select = path;

    /// <summary>
    /// Lists the logs each time the tab is opened (a run in this session adds one). The selected log stays selected,
    /// unless <see cref="Select"/> picked another one; otherwise the newest is shown.
    /// </summary>
    internal async void Load()
    {
        if (_loading)
        {
            // WHY again after it: this load already read which log to select, and a "Show log" since then picks another.
            _loadAgain = true;
            return;
        }

        _loading = true;
        RefreshButton.IsEnabled = false;
        ErrorBar.IsOpen = false;
        string? keep = _select ?? (LogsList.SelectedItem as LogRow)?.File.Path;
        _select = null;
        try
        {
            var rows = (await Task.Run(AppLogs.List)).Select(f => new LogRow(f)).ToList();
            LogsList.ItemsSource = rows;
            bool empty = rows.Count == 0;
            EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            BodyGrid.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            LogsList.SelectedItem = rows.FirstOrDefault(r => string.Equals(r.File.Path, keep, StringComparison.OrdinalIgnoreCase)) ?? rows.FirstOrDefault();
        }
        catch (Exception ex)
        {
            // WHY every exception: this runs from a tab switch without an await; anything escaping would end the app.
            // Opening the tab again tries again.
            ShowError(Strings.Format("Log_ListFailed", ex.Message));
        }
        finally
        {
            _loading = false;
            RefreshButton.IsEnabled = true;
        }

        if (_loadAgain)
        {
            _loadAgain = false;
            Load();
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => Load();

    /// <summary>Shows the selected log's text (local read, cut at the viewer's limit).</summary>
    private async void OnLogSelected(object sender, SelectionChangedEventArgs e)
    {
        // WHY a counter: a click on another log while one is still being read must not be overwritten by the older read.
        int shown = ++_shown;
        _text = null;
        CopyButton.IsEnabled = false;
        CopyPathButton.IsEnabled = false;
        if (LogsList.SelectedItem is not LogRow row)
        {
            ViewTitle.Text = "";
            ViewText.Text = "";
            return;
        }

        ViewTitle.Text = $"{row.Kind}, {row.Time}";
        CopyPathButton.IsEnabled = true;
        string text;
        try
        {
            text = await Task.Run(() => AppLogs.Read(row.File));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (shown == _shown)
            {
                ViewText.Text = "";
                ShowError(Strings.Format("Log_ReadFailed", ex.Message));
            }

            return;
        }

        if (shown != _shown)
        {
            return;
        }

        _text = text;
        ViewText.Text = text;
        CopyButton.IsEnabled = true;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_text is { } text)
        {
            Copy(text);
        }
    }

    private void OnCopyPathClick(object sender, RoutedEventArgs e)
    {
        if (LogsList.SelectedItem is LogRow row)
        {
            Copy(row.File.Path);
        }
    }

    private void Copy(string text)
    {
        if (ClipboardText.TryCopy(text) is { } error)
        {
            ShowError(Strings.Format("Log_CopyFailed", error));
        }
    }

    /// <summary>Side by side on a wide window; the list (a few rows high) above the text on a narrow one.</summary>
    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < NarrowWidth;
        ListColumn.Width = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(340);
        ViewColumn.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ListRow.Height = narrow ? new GridLength(200) : new GridLength(1, GridUnitType.Star);
        ViewRow.Height = narrow ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(ViewPanel, narrow ? 0 : 1);
        Grid.SetRow(ViewPanel, narrow ? 1 : 0);
    }

    private void ShowError(string message)
    {
        ErrorBar.Title = Strings.Get("Error_Title");
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }
}
