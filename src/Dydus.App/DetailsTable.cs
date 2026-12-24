using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>One line of the table: what the old and the new driver have.</summary>
public sealed record DetailRow(string Label, string Old, string New);

/// <summary>One line for technicians.</summary>
public sealed record DetailFact(string Label, string Value);

/// <summary>What a row shows when it is unfolded.</summary>
/// <param name="OldTitle">The title over the driver that is (or was) there.</param>
/// <param name="NewTitle">The title over the new one.</param>
/// <param name="Rows">What everyone understands.</param>
/// <param name="Facts">Device ID, INF, package: for a bug report or a search.</param>
/// <param name="Note">A sentence above the table. Empty for none.</param>
/// <param name="Copy">The whole as plain text, for "Copy all".</param>
public sealed record DriverDetails(string OldTitle, string NewTitle, IReadOnlyList<DetailRow> Rows, IReadOnlyList<DetailFact> Facts, string Note, string Copy);

/// <summary>
/// Shows <see cref="DriverDetails"/>. WHY filled only when its row unfolds: a list has a hundred rows, and hardly any of them
/// is ever unfolded.
/// </summary>
public sealed partial class DetailsTable : UserControl
{
    private bool _filled;

    public DriverDetails? Details { get; set; }

    /// <summary>For the row's <see cref="Expander.Expanding"/>: the table is the first thing in it.</summary>
    public static void OnRowExpanding(Expander row, ExpanderExpandingEventArgs args)
    {
        if ((row?.Content as Panel)?.Children[0] is DetailsTable { _filled: false, Details: { } details } table)
        {
            table._filled = true;
            table.Content = Layout(details);
        }
    }

    private static StackPanel Layout(DriverDetails details)
    {
        var all = new StackPanel { Spacing = 12 };
        if (details.Note.Length > 0)
        {
            all.Children.Add(Text(details.Note, "DetailValue"));
        }

        if (details.Rows.Count > 0)
        {
            all.Children.Add(Table(details));
        }

        if (details.Facts.Count > 0)
        {
            var facts = new Grid { ColumnSpacing = 24, RowSpacing = 4 };
            facts.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            facts.ColumnDefinitions.Add(new ColumnDefinition());
            foreach (var (i, fact) in details.Facts.Index())
            {
                facts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Put(facts, i, 0, fact.Label, "DetailLabel");
                Put(facts, i, 1, fact.Value, "DetailValue");
            }

            var part = new StackPanel { Spacing = 8, Children = { Text(Strings.Get("Details_Tech"), "BodyStrongTextBlockStyle"), facts } };
            all.Children.Add(details.Rows.Count == 0 ? part : new Border
            {
                Style = (Style)Application.Current.Resources["PanelRow"],
                Padding = new Thickness(0, 12, 0, 0),
                Child = part,
            });
        }

        return all;
    }

    private static Grid Table(DriverDetails details)
    {
        bool old = details.Rows.Any(r => r.Old.Length > 0);
        bool @new = details.Rows.Any(r => r.New.Length > 0);
        var table = new Grid { ColumnSpacing = 24, RowSpacing = 4 };
        foreach (var width in (GridLength[])[GridLength.Auto, GridLength.Auto, new(1, GridUnitType.Star)])
        {
            table.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        }

        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        if (old && @new)
        {
            // WHY no titles over a single column: there is nothing to tell apart.
            Put(table, 0, 1, details.OldTitle, "QuietText");
            Put(table, 0, 2, details.NewTitle, "QuietText");
        }

        foreach (var (i, row) in details.Rows.Index())
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Put(table, i + 1, 0, row.Label, "DetailLabel");
            Put(table, i + 1, 1, row.Old, "DetailValue");

            // WHY strong only when it differs: that is what the update changes.
            Put(table, i + 1, 2, row.New, old && row.Old.Length > 0 && row.Old != row.New ? "DetailStrong" : "DetailValue");
        }

        return table;
    }

    private static void Put(Grid grid, int row, int column, string text, string style)
    {
        if (text.Length == 0)
        {
            return;
        }

        var block = Text(text, style);
        Grid.SetRow(block, row);
        Grid.SetColumn(block, column);
        grid.Children.Add(block);
    }

    private static TextBlock Text(string text, string style) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources[style] };
}
