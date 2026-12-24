using Dydus.Core.History;
using Dydus.Engine;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>How a driver of a run ended. Each has its icon, a style <c>RunIcon&lt;name&gt;</c> in App.xaml.</summary>
internal enum RunMark
{
    /// <summary>Not ended yet.</summary>
    None,
    Installed,

    /// <summary>Installed, but Windows reports a problem with the device.</summary>
    Problem,
    Failed,

    /// <summary>Nothing changed, and nothing went wrong: cancelled, or the current driver stays.</summary>
    Unchanged,

    /// <summary>A graphics card that still waits for its driver.</summary>
    Card,
}

internal static class RunMarks
{
    public static Style Icon(this RunMark mark) => (Style)Application.Current.Resources[$"RunIcon{mark}"];

    public static RunMark Of(HistoryEntry entry) => entry.Result switch
    {
        InstallResult.Installed or InstallResult.RebootRequired => InstallReasons.Of(entry) == InstallReason.DeviceProblem ? RunMark.Problem : RunMark.Installed,
        InstallResult.KeptCurrent => RunMark.Unchanged,
        InstallResult.RolledBack => RunMark.Installed,
        _ => InstallReasons.Of(entry) is InstallReason.Cancelled or InstallReason.NoRestorePoint ? RunMark.Unchanged : RunMark.Failed,
    };
}

/// <summary>One driver in the summary of an update run, with a button when there is something to do about it.</summary>
public sealed partial class SummaryRow
{
    internal SummaryRow(RunMark mark, string name, string text)
    {
        Mark = mark;
        Name = name;
        Text = text;
    }

    internal RunMark Mark { get; }

    /// <summary>The line above the row; none for the first one in a panel without a title.</summary>
    public Thickness Line { get; internal set; } = new(0, 1, 0, 0);

    public Style Icon => Mark.Icon();

    public string Name { get; }

    public string Text { get; }

    public string Button { get; init; } = "";

    public Visibility ButtonVisibility => Button.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool IsMain { get; init; }

    public Style ButtonStyle => (Style)Application.Current.Resources[IsMain ? "AccentButtonStyle" : "DefaultButtonStyle"];

    internal Action? Clicked { get; init; }
}
