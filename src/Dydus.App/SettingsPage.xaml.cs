using System.ComponentModel;
using System.Diagnostics;
using Dydus.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>One ignore rule in the Settings tab.</summary>
public sealed class IgnoredRow(IgnoredUpdate rule)
{
    internal IgnoredUpdate Rule { get; } = rule;

    public string Name => Rule.DeviceName;

    public string What => Rule.Version is null ? Strings.Get("Settings_IgnoredAll") : Strings.Format("Settings_IgnoredVersion", Rule.Version);

    public string InstanceId => Rule.DeviceInstanceId;
}

/// <summary>The Settings tab: language, storage controller drivers, ignored updates, background check. Every change is saved at once.</summary>
public sealed partial class SettingsPage : Page
{
    private static readonly UiLanguage[] _languages = [UiLanguage.Windows, UiLanguage.English, UiLanguage.Polish];

    private bool _loading;

    public SettingsPage()
    {
        InitializeComponent();
        string windowsLanguage = AppConfig.LanguageTag(UiLanguage.Windows) == "pl-PL" ? "Polski" : "English";
        LanguageWindows.Content = Strings.Format("Settings_LanguageWindows", windowsLanguage);
        AppConfig.Changed += (_, _) =>
        {
            Refresh();
            SyncBackgroundCopy();
        };
        Activity.Changed += (_, _) => RestartAppButton.IsEnabled = Activity.CanExit;
        Refresh();
    }

    /// <summary>The tab was opened: shows the settings and reads the background check's state.</summary>
    internal void Open()
    {
        Refresh();
        if (PortableInstall.IsPortable)
        {
            // The portable app has no background check: its Task Scheduler state is left alone here.
            BackgroundBody.Visibility = Visibility.Collapsed;
            BackgroundSwitchRow.Visibility = Visibility.Collapsed;
            PortableNote.Text = Strings.Get("Portable_Note");
            PortablePanel.Visibility = Visibility.Visible;
            return;
        }

        LoadBackground();
    }

    private async void OnPortableInstallClick(object sender, RoutedEventArgs e)
    {
        PortableBar.IsOpen = false;
        PortableInstallButton.IsEnabled = false;
        string? error;
        try
        {
            // The ring starts with the first status (after the confirmation), not while the dialog asks.
            error = await PortableInstall.RunAsync(XamlRoot, text =>
            {
                PortableRing.IsActive = true;
                PortableStatus.Text = text;
            });
        }
        finally
        {
            PortableInstallButton.IsEnabled = true;
            PortableRing.IsActive = false;
            PortableStatus.Text = "";
        }

        if (error is not null)
        {
            PortableBar.Title = Strings.Get("Error_Title");
            PortableBar.Message = error;
            PortableBar.IsOpen = true;
            PortableBar.StartBringIntoView();
        }
    }

    /// <summary>Shows the current settings. Called when the tab is opened and after every change.</summary>
    internal void Refresh()
    {
        _loading = true;
        try
        {
            var settings = AppConfig.Settings;
            LanguageChoice.SelectedIndex = Array.IndexOf(_languages, settings.Language);
            StorageSwitch.IsOn = settings.SelectStorageDrivers;
            var rows = settings.Ignored.Select(r => new IgnoredRow(r)).OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            IgnoredList.ItemsSource = rows;
            IgnoredEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // Only the language read at startup is in use; a different saved choice needs a restart.
            LanguageRestartBar.IsOpen = settings.Language != AppConfig.StartupLanguage
                && AppConfig.LanguageTag(settings.Language) != AppConfig.LanguageTag(AppConfig.StartupLanguage);
            RestartAppButton.IsEnabled = Activity.CanExit;
            if (AppConfig.LoadError is { } error)
            {
                ShowError(Strings.Format("Warning_Settings", error));
            }
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && LanguageChoice.SelectedIndex is >= 0 and var index && _languages[index] != AppConfig.Settings.Language)
        {
            Save(AppConfig.Settings with { Language = _languages[index] });
        }
    }

    private void OnStorageToggled(object sender, RoutedEventArgs e)
    {
        if (!_loading && StorageSwitch.IsOn != AppConfig.Settings.SelectStorageDrivers)
        {
            Save(AppConfig.Settings with { SelectStorageDrivers = StorageSwitch.IsOn });
        }
    }

    private void OnRemoveIgnoredClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is IgnoredRow row)
        {
            Save(AppConfig.Settings.StopIgnoring(row.Rule));
        }
    }

    /// <summary>Starts a new DYDUŚ and ends this one, so the language is applied.</summary>
    private void OnRestartAppClick(object sender, RoutedEventArgs e)
    {
        if (!Activity.CanExit || Environment.ProcessPath is not { } path)
        {
            return;
        }

        try
        {
            // WHY no shell: this process is elevated, so the new one starts elevated without another UAC prompt.
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = false });
        }
        catch (Win32Exception ex)
        {
            ShowError(Strings.Format("Error_RestartApp", ex.Message));
            return;
        }

        Application.Current.Exit();
    }

    private void Save(AppSettings next)
    {
        if (AppConfig.TrySave(next, out string? error))
        {
            ErrorBar.IsOpen = false;
        }
        else
        {
            ShowError(Strings.Format("Error_SaveSettings", error ?? ""));
            Refresh();
        }
    }

    private void ShowError(string message)
    {
        ErrorBar.Title = Strings.Get("Error_Title");
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }
}
