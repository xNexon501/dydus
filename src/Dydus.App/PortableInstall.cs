using Dydus.Core;
using Dydus.Core.Logging;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// The portable app's "Install" (Settings and the results screen's offer): installs DYDUŚ into Program Files, which
/// brings the background check the portable app can't have.
/// </summary>
internal static class PortableInstall
{
    /// <summary>
    /// This is the portable app: one exe that carries its files (it ships no notifier, so no background check).
    /// WHY not "no notifier next to it": a development build run from its own folder has none either, and must not
    /// offer to install a release over Program Files.
    /// </summary>
    public static bool IsPortable { get; } = PortableFiles.Folder is not null;

    /// <summary>The user declined the install offer: it is not shown again. A failed save only means it may show once more.</summary>
    public static void OfferAnswered()
    {
        if (!AppConfig.Settings.InstallOfferAnswered)
        {
            AppConfig.TrySave(AppConfig.Settings with { InstallOfferAnswered = true }, out _);
        }
    }

    private static string ReleasesPage => ProductInfo.RepositoryUrl + "/releases";

    /// <summary>The install, from the question to the start of the installer (<see cref="SetupRun"/>).</summary>
    /// <returns>An error to show, or null: cancelled, already running, or the app is closing.</returns>
    public static Task<Fault?> RunAsync(XamlRoot root, Action<string> status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var question = Dialogs.Create(
            root,
            Strings.Get("Portable_ConfirmTitle"),
            Dialogs.Text(Strings.Get("Portable_ConfirmBody")),
            Strings.Get("Portable_Install"),
            null,
            Strings.Get("Dialog_Cancel"));
        question.DefaultButton = ContentDialogButton.Primary;
        return SetupRun.RunAsync(
            question,
            LogKind.AppInstall,
            $"Install of the newest {ProductInfo.Name} by the portable {BackgroundCheck.RunningVersion}",
            Strings.Get("Portable_Busy"),
            (progress, log) => AppInstall.DownloadLatestAsync(progress, log, CancellationToken.None),
            () => { },
            ex => Fault.Of("Portable_Failed", ex).With(Strings.Format("Portable_ByHand", ReleasesPage)),
            s => status(s.Text));
    }
}
