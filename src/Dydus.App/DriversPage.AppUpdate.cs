using Dydus.Core.Background;
using Dydus.Engine;
using Dydus.Sources;
using Dydus.Sources.AppUpdate;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>A newer DYDUŚ: one line in the results, and once after an update what came of it.</summary>
public sealed partial class DriversPage
{
    private AppRelease? _newRelease;
    private AppUpdateOutcome? _outcome;

    /// <summary>
    /// Part of a scan: asks GitHub for a newer DYDUŚ, at the same time as everything else. The scan never waits for it, and an
    /// error is only logged: the results are about drivers.
    /// </summary>
    private async void FindNewRelease(CheckSteps view)
    {
        if (SetupRun.Running)
        {
            return;
        }

        _newRelease = null;
        AppUpdateBar.IsOpen = false;
        string line;
        try
        {
            var latest = await Task.Run(() => EngineCalls.Current.LatestRelease(CancellationToken.None));
            line = latest is null ? "DYDUŚ: no release found" : $"DYDUŚ: the newest version is {latest.Version}, this is {BackgroundCheck.RunningVersion}";
            if (latest is not null && !SetupRun.Running && AppUpdateRule.ShowsLine(latest.Version, BackgroundCheck.RunningVersion, AppConfig.Settings.ClosedRelease))
            {
                _newRelease = latest;
                ShowNewRelease();
            }
        }
        catch (SourceException ex)
        {
            line = $"DYDUŚ: GitHub could not be asked for a newer version: {ex.Message}";
        }

        view.Log(line);
        view.SaveAgain();
    }

    private void ShowNewRelease()
    {
        AppUpdateBar.Severity = InfoBarSeverity.Informational;
        AppUpdateBar.Message = Strings.Format("AppUpdate_Line", _newRelease!.Version);
        AppUpdateButton.Content = Strings.Get(AppUpdate.CanInstall ? "AppUpdate_Update" : "AppUpdate_OpenPage");
        AppUpdateBar.IsOpen = true;
    }

    private async void OnAppUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_newRelease is not { } release || SetupRun.Running)
        {
            return;
        }

        if (!AppUpdate.CanInstall)
        {
            if (await WebLinks.OpenAsync(release.PageUrl) is { } problem)
            {
                AppUpdateBar.Message = problem;
            }

            return;
        }

        AppUpdateButton.IsEnabled = false;
        Fault? error;
        try
        {
            error = await AppUpdate.RunAsync(XamlRoot, release, status =>
            {
                AppUpdateBar.Severity = InfoBarSeverity.Informational;
                AppUpdateBar.Message = status.Text;
                AppUpdateBar.IsClosable = false;
                AppUpdateProgress.Visibility = Visibility.Visible;
                AppUpdateProgress.IsIndeterminate = status.Done is null;
                AppUpdateProgress.Value = status.Done ?? 0;
            });
        }
        finally
        {
            AppUpdateButton.IsEnabled = true;
            AppUpdateBar.IsClosable = true;
            AppUpdateProgress.Visibility = Visibility.Collapsed;
        }

        ShowNewRelease();
        if (error is not null)
        {
            AppUpdateBar.Severity = InfoBarSeverity.Error;
            AppUpdateBar.Message = error.Short;
        }
    }

    /// <summary>
    /// Not when an error is closed: the user wanted this version, so the next scan offers it again. A failed save only means that
    /// the line may show once more.
    /// </summary>
    private void OnAppUpdateCloseClick(InfoBar sender, object args)
    {
        if (_newRelease is { } release && sender.Severity != InfoBarSeverity.Error)
        {
            AppConfig.TrySave(AppConfig.Settings with { ClosedRelease = release.Version.ToString() }, out _);
        }
    }

    /// <summary>Once, at the first start after an update of DYDUŚ.</summary>
    internal void ShowAppUpdated(AppUpdateOutcome outcome)
    {
        _outcome = outcome;
        AppUpdatedBar.Severity = outcome.Installed ? InfoBarSeverity.Success : InfoBarSeverity.Warning;
        AppUpdatedBar.Message = outcome.Installed
            ? Strings.Format("AppUpdate_Done", outcome.Version)
            : Strings.Format("AppUpdate_NotDone", outcome.Version, BackgroundCheck.RunningVersion);
        AppUpdatedButton.Content = Strings.Get(outcome.Installed ? "AppUpdate_WhatsNew" : "AppUpdate_OpenPage");
        AppUpdatedBar.IsOpen = true;
    }

    private async void OnAppUpdatedClick(object sender, RoutedEventArgs e)
    {
        if (_outcome is { } outcome && await WebLinks.OpenAsync(AppUpdate.PageOf(outcome.Version)) is { } problem)
        {
            AppUpdatedBar.Message = problem;
        }
    }
}
