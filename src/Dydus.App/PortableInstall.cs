using System.Globalization;
using Dydus.Core;
using Dydus.Engine;
using Dydus.Sources.Download;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// The portable app's "Install" (Settings and the results screen's offer): installs DYDUŚ into Program Files, which
/// brings the background check the portable app can't have.
/// </summary>
internal static class PortableInstall
{
    private static bool _running;

    /// <summary>
    /// This is the portable app: the single-file exe, unpacked by .NET (it ships no notifier, so no background check).
    /// WHY not "no notifier next to it": a development build run from its own folder has none either, and must not
    /// offer to install a release over Program Files.
    /// </summary>
    public static bool IsPortable { get; } = PortableExtraction.Locate(AppContext.BaseDirectory, Environment.ProcessPath) is not null;

    /// <summary>The user declined the install offer: it is not shown again. A failed save only means it may show once more.</summary>
    public static void OfferAnswered()
    {
        if (!AppConfig.Settings.InstallOfferAnswered)
        {
            AppConfig.TrySave(AppConfig.Settings with { InstallOfferAnswered = true }, out _);
        }
    }

    private static string ReleasesPage => ProductInfo.RepositoryUrl + "/releases";

    /// <summary>
    /// Asks, downloads the latest release's installer (progress shown through <paramref name="status"/>), starts it and
    /// closes the app; the installer waits for that, installs, and opens the installed DYDUŚ.
    /// </summary>
    /// <returns>An error to show, or null: cancelled, already running, or the app is closing.</returns>
    public static async Task<string?> RunAsync(XamlRoot root, Action<string> status)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (_running || Dialogs.AnyOpen)
        {
            return null;
        }

        if (!Activity.CanExit)
        {
            return Strings.Get("Portable_Busy");
        }

        _running = true;
        try
        {
            var dialog = Dialogs.Create(
                root,
                Strings.Get("Portable_ConfirmTitle"),
                Dialogs.Text(Strings.Get("Portable_ConfirmBody")),
                Strings.Get("Portable_Install"),
                null,
                Strings.Get("Dialog_Cancel"));
            dialog.DefaultButton = ContentDialogButton.Primary;
            if (await Dialogs.ShowAsync(dialog) != ContentDialogResult.Primary)
            {
                return null;
            }

            status(Strings.Get("Portable_Downloading"));
            var progress = new Progress<DownloadProgress>(p => status(Describe(p)));
            string installer = await Task.Run(() => AppInstall.DownloadAsync(progress, CancellationToken.None));

            // WHY checked again: an update may have been started during the download, and the installer would wait
            // for it and then give up.
            if (!Activity.CanExit)
            {
                return Strings.Get("Portable_Busy");
            }

            status(Strings.Get("Portable_Starting"));
            AppInstall.Start(installer);
            Application.Current.Exit();
            return null;
        }
        catch (Exception ex) when (AppInstall.IsError(ex))
        {
            return Strings.Format("Portable_Failed", ex.Message, ReleasesPage);
        }
        finally
        {
            _running = false;
        }
    }

    private static string Describe(DownloadProgress progress)
    {
        var culture = CultureInfo.CurrentCulture;
        string done = (progress.Bytes / 1048576.0).ToString("0", culture);
        return progress.TotalBytes is { } total
            ? Strings.Format("Portable_Progress", done, (total / 1048576.0).ToString("0", culture))
            : Strings.Format("Portable_ProgressNoTotal", done);
    }
}
