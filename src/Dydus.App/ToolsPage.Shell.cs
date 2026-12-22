using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The Tools tab's frame: four tiles, and the tool opened from one of them with its own page.</summary>
public sealed partial class ToolsPage
{
    /// <summary>The names are the tiles' Tags and the start of each tool's texts in the resources.</summary>
    private enum Tool
    {
        Problems,
        Offline,
        Backup,
        Cleanup,
    }

    /// <param name="Bar">The bottom bar; null for a tool whose buttons are in its list.</param>
    /// <param name="Other">The tool that can't work at the same time: one fix or removal, and one folder step.</param>
    private sealed record ToolPage(string Title, Button Tile, TextBlock State, FrameworkElement View, ToolStatus Status, Border? Bar, Tool Other);

    private Dictionary<Tool, ToolPage> _tools = [];

    /// <summary>The open tool, or null while the tiles show.</summary>
    private Tool? _open;

    private void SetUpTools()
    {
        static string Title(Tool tool) => Strings.Get($"{tool}_Title/Text");
        _tools = new()
        {
            [Tool.Problems] = new(Title(Tool.Problems), ProblemsTile, ProblemsState, ProblemsView, ProblemsStatus, null, Tool.Cleanup),
            [Tool.Offline] = new(Title(Tool.Offline), OfflineTile, OfflineState, OfflineView, OfflineStatus, OfflineBar, Tool.Backup),
            [Tool.Backup] = new(Title(Tool.Backup), BackupTile, BackupState, BackupView, BackupStatus, BackupBar, Tool.Offline),
            [Tool.Cleanup] = new(Title(Tool.Cleanup), CleanupTile, CleanupState, CleanupView, CleanupStatus, CleanupBar, Tool.Problems),
        };
        foreach (var (tool, page) in _tools)
        {
            AutomationProperties.SetName(page.Tile, page.Title);
            AutomationProperties.SetHelpText(page.Tile, Strings.Get($"{tool}_Body/Text"));
        }

        OfflineStatus.StopRequested += (_, _) => StopFolderStep();
        BackupStatus.StopRequested += (_, _) => StopFolderStep();
        foreach (var step in new[] { OfflineStep1, OfflineStep2, OfflineStep3, BackupStep1, BackupStep2 })
        {
            string uid = step.Name.Replace("Step", "_Step", StringComparison.Ordinal);
            AutomationProperties.SetName(step, $"{step.Tag}. {Strings.Get(uid + "Title/Text")}: {Strings.Get(uid + "Caption/Text")}");
        }

        OfflineStep1.IsChecked = true;
        BackupStep1.IsChecked = true;
        UpdateCleanupTotal();
        Open(null);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => StatusScroll.MaxHeight = e.NewSize.Height * 0.45;

    private void OnTileClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse(tag, out Tool tool))
        {
            Open(tool);

            // WHY: the clicked tile is hidden now, and the keyboard focus would fall back to the window's title bar.
            BackButton.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>Opens "PC without internet", from the Drivers tab when a scan found no connection.</summary>
    internal void OpenOffline() => Open(Tool.Offline);

    /// <summary>Opens "Old driver packages" and reads them, from the summary after a restart.</summary>
    internal void OpenCleanup()
    {
        Open(Tool.Cleanup);
        Find(afterRemoval: false);
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => ShowTiles();

    /// <summary>Back to the tiles, from the link above the title or a second click on "Tools" in the menu.</summary>
    internal void ShowTiles()
    {
        if (_open is { } tool)
        {
            CloseSeenResults();
            Open(null);
            _tools[tool].Tile.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>The open tool's page is left, for the tiles or for another tab.</summary>
    internal void CloseSeenResults()
    {
        if (_open is { } tool)
        {
            _tools[tool].Status.CloseSeenResult();
        }
    }

    private void Open(Tool? open)
    {
        _open = open;
        TilesView.Visibility = Show(open is null);
        foreach (var (tool, page) in _tools)
        {
            var shown = Show(tool == open);
            page.View.Visibility = shown;
            page.Status.Visibility = shown;
            if (page.Bar is { } bar)
            {
                bar.Visibility = shown;
            }
        }

        string name = open?.ToString() ?? "Tools";
        TitleText.Text = Strings.Get($"{name}_Title/Text");
        BodyText.Text = Strings.Get($"{name}_Body/Text");
        HowText.Text = open is null ? "" : Strings.Get($"{name}_How");
        BackButton.Visibility = Show(open is not null);
        HowButton.Visibility = Show(open is not null);
        RefreshButton.Visibility = Show(open == Tool.Problems);
        UpdateTiles();
    }

    /// <summary>
    /// The line at the bottom of each tile (what the tool found, that it works now, or what to know before), and on a
    /// tool's own page why its buttons are off while another one works.
    /// </summary>
    private void UpdateTiles()
    {
        foreach (var (tool, page) in _tools)
        {
            bool working = page.Status.IsBusy;
            bool warning = !working && tool == Tool.Problems && _problemCount > 0;
            page.State.Text = working ? Strings.Get("Tools_Working")
                : warning ? Strings.Format("Problems_Count", _problemCount!)
                : tool != Tool.Problems ? Strings.Get($"{tool}_Know")
                : _problemCount is null ? ""
                : Strings.Get("Tools_Empty/Text");
            page.State.Style = (Style)Resources[warning ? "TileWarning" : "TileState"];

            // WHY _finding is left out: reading the driver store changes nothing, so a device can be fixed meanwhile.
            var other = _tools[page.Other];
            bool blocked = other.Status.IsBusy && !(tool == Tool.Problems && _finding);
            page.Status.ShowOther(blocked ? Strings.Format("Tools_OtherWorking", other.Title) : "");
        }
    }

    private static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The bar's main button has the accent colour. WHY set in code: which one it is changes once a list is there.</summary>
    private static void SetMain(Button button, bool main) =>
        button.Style = (Style)Application.Current.Resources[main ? "AccentButtonStyle" : "DefaultButtonStyle"];
}
