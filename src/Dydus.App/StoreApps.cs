using System.ComponentModel;
using Dydus.Core.Gpu;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Windows.Management.Deployment;

namespace Dydus.App;

/// <summary>Looks for an app of the Microsoft Store and opens its page there.</summary>
internal static class StoreApps
{
    /// <summary>Whether the logged-on user has the app; null when Windows did not say.</summary>
    public static bool? IsInstalled(StoreApp app) => IsInstalled(app.FamilyName);

    private static bool? IsInstalled(string familyName) =>
        StoreApp.IsInstalled(familyName, ShellUser.Sid, (user, family) => new PackageManager().FindPackagesForUser(user, family).Any());

    /// <summary>
    /// Removes a package for every user. WHY every user: AMD's installer adds it for the one who ran it, which is not always the
    /// one who runs this. Does nothing when nobody has it. Not on the window's thread.
    /// </summary>
    public static void Remove(string familyName)
    {
        var packages = new PackageManager();
        foreach (var package in packages.FindPackages(familyName).ToList())
        {
            packages.RemovePackageAsync(package.Id.FullName, RemovalOptions.RemoveForAllUsers).AsTask().Wait(_removeLimit);
        }
    }

    /// <summary>WHY a limit: nothing waits for the result, and the package service can be busy with updates for minutes.</summary>
    private static readonly TimeSpan _removeLimit = TimeSpan.FromMinutes(1);

    /// <returns>Null when Windows was asked to open the page, else what to tell the user.</returns>
    public static async Task<string?> OpenAsync(StoreApp app)
    {
        // WHY looked for first: without the Store the shell reports no error, Windows shows a question of its own about an
        // unknown kind of link. When it is not known, the shell is asked anyway.
        bool? store = await Task.Run(() => IsInstalled(StoreApp.StoreFamilyName));
        return store != false && await ShellLauncher.OpenStorePageAsync(app.ProductId) is null
            ? null
            : WebLinks.NotOpened(app.WebPage, "Store");
    }
}

/// <summary>An app of the Store in the list of a graphics card's options: a button instead of a tick, DYDUŚ does not install it.</summary>
public sealed partial class StoreAppItem : INotifyPropertyChanged
{
    private StoreAppItem(StoreApp app, string key)
    {
        App = app;
        Name = Strings.Get($"StoreApp_{key}");
        What = Strings.Get($"StoreApp_{key}_What");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal StoreApp App { get; }

    public string Name { get; }

    public string What { get; }

    /// <summary>Whether it is installed. Empty when it is not, or when nobody has looked yet: the button says enough then.</summary>
    public string Note { get; private set; } = "";

    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>What a screen reader says after the button's text.</summary>
    public string Help => $"{Name}. {What} {Note}".TrimEnd();

    /// <summary>The apps for a maker's cards.</summary>
    internal static IReadOnlyList<StoreAppItem> For(GpuVendor vendor) =>
        vendor == GpuVendor.Nvidia ? [new StoreAppItem(StoreApp.NvidiaControlPanel, nameof(StoreApp.NvidiaControlPanel))] : [];

    /// <param name="installed">Null when it could not be found out.</param>
    internal void Show(bool? installed)
    {
        Note = installed switch
        {
            true => Strings.Get("StoreApp_Installed"),
            false => "",
            null => Strings.Get("StoreApp_CannotRead"),
        };

        // An empty name: every property.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    }
}
