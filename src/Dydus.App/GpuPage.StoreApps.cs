using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>The apps of the Microsoft Store among the options: whether they are installed, and the way to their page.</summary>
public sealed partial class GpuPage
{
    /// <summary>Counts the readings: an older one that ends later is dropped.</summary>
    private int _storeAppsRead;

    /// <summary>Looks whether the apps are installed. Read together with the options, never on its own.</summary>
    private async void ReadStoreApps(IReadOnlyList<GpuRow> rows)
    {
        int read = ++_storeAppsRead;
        var items = rows.SelectMany(r => r.OptionGroups).SelectMany(g => g.StoreApps).ToList();
        if (items.Count == 0)
        {
            return;
        }

        // Never throws: what can't be read is null.
        var found = await Task.Run(() => items.Select(i => i.App).Distinct().ToDictionary(a => a, a => EngineCalls.Current.HasStoreApp(a)));
        if (read == _storeAppsRead)
        {
            foreach (var item in items)
            {
                item.Show(found[item.App]);
            }
        }
    }

    private async void OnStoreAppClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is StoreAppItem item && await StoreApps.OpenAsync(item.App) is { } problem)
        {
            ShowError(new Fault(problem));
        }
    }
}
