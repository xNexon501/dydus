using System.ComponentModel;
using System.Diagnostics;
using Dydus.Core.Settings;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The Settings tab: background check, Windows Update and drivers, storage controller drivers, skipped updates, language. Every change is saved at once.</summary>
public sealed partial class SettingsPage : Page
{
    private static readonly UiLanguage[] _languages = [UiLanguage.Windows, UiLanguage.English, UiLanguage.Polish];

    private bool _loading;

    /// <summary>Windows Update was told to leave drivers out, or to have them again.</summary>
    internal event EventHandler? KeepOutChanged;

    public SettingsPage()
    {
        InitializeComponent();
        string windowsLanguage = AppConfig.LanguageTag(UiLanguage.Windows) == "pl-PL" ? "Polski" : "English";
        LanguageWindows.Content = Strings.Format("Settings_LanguageWindows", windowsLanguage);
        KeepOutHome.Visibility = EngineCalls.Current.CanKeepDriversOut() ? Visibility.Collapsed : Visibility.Visible;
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
            BackgroundPanel.Visibility = Visibility.Collapsed;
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

            // WHY read from Windows each time: it is Windows' own setting, and somebody else may have changed it.
            bool? keptOut = EngineCalls.Current.KeepsDriversOut();
            KeepOutSwitch.IsOn = keptOut == true;
            KeepOutSwitch.IsEnabled = keptOut is not null;
            ShowSkipped();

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

    private void OnKeepOutToggled(object sender, RoutedEventArgs e)
    {
        if (_loading || KeepOutSwitch.IsOn == EngineCalls.Current.KeepsDriversOut())
        {
            return;
        }

        if (EngineCalls.Current.KeepDriversOut(KeepOutSwitch.IsOn) is { } error)
        {
            ShowError(Strings.Format("Error_KeepOut", error));
            Refresh();
        }
        else
        {
            ErrorBar.IsOpen = false;
            KeepOutChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private async void OnRemoveSkippedClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SkippedRow row)
        {
            return;
        }

        if (row.Rule is { } rule)
        {
            Save(AppConfig.Settings.StopIgnoring(rule));
        }
        else if (row.Undo is { } undo)
        {
            await RunBackgroundAsync(() => EngineCalls.Current.ChangeNotifications(undo));
        }
    }

    /// <summary>The app's ignored updates and, while the background check is on, what was skipped on its notifications.</summary>
    private void ShowSkipped()
    {
        var rows = SkippedRow.For(AppConfig.Settings.Ignored, _notifications);
        SkippedList.ItemsSource = rows;
        SkippedTitle.Text = Strings.Format("Settings_SkippedCount", rows.Count);
        SkippedNames.Text = string.Join(", ", rows.Select(r => r.Name).Distinct());

        // Rules that could not be read (the error bar says why) are not "none".
        bool unread = _background is { IsOn: true } && _notifications is null;
        SkippedNone.Visibility = rows.Count == 0 && !unread ? Visibility.Visible : Visibility.Collapsed;
        SkippedExpander.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string OnOff(bool on) => Strings.Get(on ? "Settings_On" : "Settings_Off");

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
