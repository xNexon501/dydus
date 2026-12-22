using System.Globalization;
using Dydus.Engine;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>How far a run is, in measured numbers (<see cref="RunNumbers"/>).</summary>
public sealed partial class RunBar : UserControl
{
    public RunBar() => InitializeComponent();

    internal void Show(RunNumbers now)
    {
        Bar.Opacity = 1;
        Bar.Value = now.Share;
        DownloadText.Text = Downloaded(now);
        TimeText.Text = Strings.Format("Run_Time", RunText.Time(now.Elapsed));

        // WHY: a screen reader stops at the bar, and its own value is a share without a meaning.
        AutomationProperties.SetName(Bar, DownloadText.Text.Length > 0 ? $"{DownloadText.Text}. {TimeText.Text}" : TimeText.Text);
    }

    /// <summary>The run is over: the numbers stay. WHY by opacity: what is below must not move.</summary>
    internal void End() => Bar.Opacity = 0;

    private static string Downloaded(RunNumbers now)
    {
        if (now.Bytes == 0 && now.TotalBytes is null)
        {
            return "";
        }

        string text = now.TotalBytes is { } total && now.Bytes < total
            ? Strings.Format("Run_DownloadedOf", Megabytes(now.Bytes), Megabytes(total))
            : Strings.Format("Run_Downloaded", Megabytes(now.Bytes));
        return now.BytesPerSecond is { } speed
            ? $"{text}, {Strings.Format("Run_Speed", (speed / (1024.0 * 1024)).ToString("0.0", CultureInfo.CurrentCulture))}"
            : text;
    }

    private static string Megabytes(long bytes) => (bytes / (1024.0 * 1024)).ToString("N0", CultureInfo.CurrentCulture);
}
