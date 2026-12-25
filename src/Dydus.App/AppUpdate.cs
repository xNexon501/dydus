using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Sources.AppUpdate;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// DYDUŚ updates itself: one question, whether it comes from About, from the results or from a notification. Only after a
/// click, and never while drivers are being changed.
/// </summary>
internal static class AppUpdate
{
    /// <summary>
    /// This is the installed app. The portable one and a copy in another folder only lead to the release page. WHY: the
    /// installer writes to Program Files, so they would stay as old as they are.
    /// </summary>
    public static bool CanInstall { get; } = IsInstalled();

    /// <summary>The release notes of <paramref name="version"/>.</summary>
    public static Uri PageOf(AppVersion version) => new($"{ProductInfo.RepositoryUrl}/releases/tag/v{version}");

    /// <summary>The update to <paramref name="release"/>, from the question to the start of its installer (<see cref="SetupRun"/>).</summary>
    /// <returns>An error to show, or null: cancelled, already running, or the app is closing.</returns>
    public static Task<Fault?> RunAsync(XamlRoot root, AppRelease release, Action<SetupStatus> status)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(status);
        string version = release.Version.ToString();
        var problem = Dialogs.Text("");
        problem.Visibility = Visibility.Collapsed;
        var question = Dialogs.Create(
            root,
            Strings.Format("AppUpdate_Title", version),
            new StackPanel { Spacing = 12, Children = { Dialogs.Text(Strings.Format("AppUpdate_Body", BackgroundCheck.RunningVersion)), problem } },
            Strings.Get("AppUpdate_Update"),
            Strings.Get("AppUpdate_WhatsNew"),
            Strings.Get("Dialog_Cancel"));
        question.DefaultButton = ContentDialogButton.Primary;
        question.SecondaryButtonClick += async (_, e) =>
        {
            // The question stays open: the page is there to help with the answer.
            e.Cancel = true;
            if (await WebLinks.OpenAsync(release.PageUrl) is { } text)
            {
                problem.Text = text;
                problem.Visibility = Visibility.Visible;
            }
        };
        return SetupRun.RunAsync(
            question,
            LogKind.AppUpdate,
            $"Update of the installed {ProductInfo.Name} {BackgroundCheck.RunningVersion} to {version}",
            Strings.Get("AppUpdate_Busy"),
            (progress, log) => EngineCalls.Current.DownloadUpdate(release, progress, log),
            () => AppConfig.TrySave(AppConfig.Settings with { UpdatingTo = version }, out _),
            ex => Fault.Of("AppUpdate_Failed", ex).With(Strings.Format("AppUpdate_ByHand", release.PageUrl)),
            status);
    }

    /// <summary>What came of an update that was started before this start; null when none was, or its installer still works. Says it once.</summary>
    public static AppUpdateOutcome? TakeOutcome()
    {
        var outcome = AppUpdateRule.Outcome(AppConfig.Settings.UpdatingTo, BackgroundCheck.RunningVersion);
        if (outcome is { Installed: false } && AppInstall.StillRuns())
        {
            return null;
        }

        if (AppConfig.Settings.UpdatingTo is not null)
        {
            // A failed save only means that it is said once more.
            AppConfig.TrySave(AppConfig.Settings with { UpdatingTo = null }, out _);
        }

        return outcome;
    }

    private static bool IsInstalled()
    {
#if DEBUG
        if (Preview.On)
        {
            return true;
        }

#endif
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), ProductInfo.AsciiName);
        return !PortableInstall.IsPortable && string.Equals(Path.GetDirectoryName(Environment.ProcessPath), folder, StringComparison.OrdinalIgnoreCase);
    }
}
