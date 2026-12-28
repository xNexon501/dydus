using Dydus.Core.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>One tool's log, progress and result, the same on every tool's page.</summary>
public sealed partial class ToolStatus : UserControl
{
    public ToolStatus() => InitializeComponent();

    /// <summary>The user clicked "Stop".</summary>
    internal event EventHandler? StopRequested;

    internal bool IsBusy { get; private set; }

    /// <summary>"Stop" was clicked and the step has not ended yet: later progress must not replace "Stopping...".</summary>
    internal bool IsStopping { get; private set; }

    internal bool HasResult => ResultBar.IsOpen;

    internal string BusyText
    {
        get => BusyLine.Text;
        set => BusyLine.Text = value;
    }

    /// <summary>Follows <paramref name="log"/> from now on, in place of the run shown before.</summary>
    internal void ShowLog(RunLog log)
    {
        Log.Attach(log);
        LogFold.Visibility = Visibility.Visible;
    }

    internal void HideLog() => LogFold.Visibility = Visibility.Collapsed;

    private void OnLogExpanding(Expander sender, ExpanderExpandingEventArgs args) => Log.Open();

    private void OnLogCollapsed(Expander sender, ExpanderCollapsedEventArgs args) => Log.Close();

    internal void ShowBusy(string text, bool stoppable = false)
    {
        IsBusy = true;
        IsStopping = false;
        BusyLine.Text = text;
        StopButton.Visibility = stoppable ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = true;
        BusyPanel.Visibility = Visibility.Visible;
    }

    internal void ShowStopping()
    {
        IsStopping = true;
        StopButton.IsEnabled = false;
        BusyLine.Text = Strings.Get("Offline_Stopping");
    }

    internal void HideBusy()
    {
        IsBusy = false;
        IsStopping = false;
        BusyPanel.Visibility = Visibility.Collapsed;
        ProgressLine.Visibility = Visibility.Collapsed;
    }

    /// <summary>The bar under the busy line; hidden again when the step ends.</summary>
    internal void ShowProgress(double value, double maximum)
    {
        ProgressLine.Maximum = maximum;
        ProgressLine.Value = value;
        ProgressLine.Visibility = Visibility.Visible;
    }

    internal void ShowResult(InfoBarSeverity severity, string title, string message, bool showRestart = false)
    {
        ResultDetails.Clear();
        ResultBar.Severity = severity;
        ResultBar.Title = title;
        ResultBar.Message = message;
        RestartButton.Visibility = showRestart ? Visibility.Visible : Visibility.Collapsed;
        ResultBar.IsOpen = true;

        // WHY deferred: it has no place on the page before the next layout. Only matters when the status area scrolls.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => ResultBar.StartBringIntoView());
    }

    internal void ShowResult(Fault fault, bool showRestart = false)
    {
        ShowResult(InfoBarSeverity.Error, fault.Title, fault.Why, showRestart);
        fault.ShowIn(ResultBar, ResultDetails);
    }

    internal void AddToResult(string text) => ResultBar.Message += " " + text;

    internal void CloseResult() => ResultBar.IsOpen = false;

    /// <summary>
    /// The page was left: the result and its log were seen, and next to a list read again later they would be wrong. WHY
    /// not one that asks for a Windows restart: that still has to be done. WHY not while the tool works: how it ends was
    /// not seen yet.
    /// </summary>
    internal void CloseSeenResult()
    {
        if (!IsBusy && !(HasResult && RestartButton.Visibility == Visibility.Visible))
        {
            CloseResult();
            HideLog();
        }
    }

    /// <summary>Says that another tool is working; empty when none is.</summary>
    internal void ShowOther(string text)
    {
        OtherText.Text = text;
        OtherText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnStopClick(object sender, RoutedEventArgs e) => StopRequested?.Invoke(this, EventArgs.Empty);

    private void OnRestartClick(object sender, RoutedEventArgs e) =>
        RunDialogs.Restart(this, fault => ShowResult(fault));
}
