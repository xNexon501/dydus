using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The list of a running update, the same on the Drivers tab and on the Graphics card tab.</summary>
public sealed partial class RunRows : UserControl
{
    public RunRows() => InitializeComponent();

    internal void Show(ObservableCollection<UpdateItem> items)
    {
        if (!ReferenceEquals(RowsList.ItemsSource, items))
        {
            RowsList.ItemsSource = items;
            items.CollectionChanged += (_, _) => ShowCount(items.Count);
        }

        ShowCount(items.Count);
    }

    internal void BringIntoView(int index) =>
        (RowsList.ContainerFromIndex(index) as FrameworkElement)?.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5 });

    private void ShowCount(int count) => CountText.Text = count.ToString(CultureInfo.CurrentCulture);
}
