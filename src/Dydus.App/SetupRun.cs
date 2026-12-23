using System.Globalization;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Sources.AppUpdate;
using Dydus.Sources.Download;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>What a download of DYDUŚ's installer shows: a line of text, and how far it is (0 to 1) when that is known.</summary>
internal readonly record struct SetupStatus(string Text, double? Done);

/// <summary>
/// Asks, downloads DYDUŚ's installer, starts it and closes the app: for the portable app's "Install" and for an update of
/// DYDUŚ. The installer waits for the app to close, installs, and opens the installed DYDUŚ.
/// </summary>
internal static class SetupRun
{
    /// <summary>One at a time, whichever button started it.</summary>
    public static bool Running { get; private set; }

    /// <param name="question">The question to ask first; its primary button means yes.</param>
    /// <param name="kind">The kind of the log it writes from the yes on; the next start of DYDUŚ completes it (<see cref="AppLogs.CompleteSetup"/>).</param>
    /// <param name="about">The log's first line.</param>
    /// <param name="busy">What to say while drivers are being changed.</param>
    /// <param name="download">Downloads the installer and returns its path.</param>
    /// <param name="started">Called once the installer runs; it waits for this app to end.</param>
    /// <param name="failed">What to say about an error, from its message.</param>
    /// <returns>An error to show, or null: cancelled, already running, or the app is closing.</returns>
    public static async Task<string?> RunAsync(
        ContentDialog question,
        LogKind kind,
        string about,
        string busy,
        Func<IProgress<DownloadProgress>, Action<string>, Task<string>> download,
        Action started,
        Func<string, string> failed,
        Action<SetupStatus> status)
    {
        if (Running || Dialogs.AnyOpen)
        {
            return null;
        }

        if (!Activity.CanExit)
        {
            return busy;
        }

        Running = true;
        try
        {
            return await Dialogs.ShowAsync(question) == ContentDialogResult.Primary
                ? await InstallAsync(new RunLog(kind, DateTimeOffset.UtcNow), about, busy, download, started, failed, status)
                : null;
        }
        finally
        {
            Running = false;
        }
    }

    private static async Task<string?> InstallAsync(
        RunLog log,
        string about,
        string busy,
        Func<IProgress<DownloadProgress>, Action<string>, Task<string>> download,
        Action started,
        Func<string, string> failed,
        Action<SetupStatus> status)
    {
        log.Line(about);
        try
        {
            status(new SetupStatus(Strings.Get("Portable_Downloading"), null));
            bool loading = true;
            var progress = new Progress<DownloadProgress>(p =>
            {
                // WHY asked: the last reports are delivered after the download has ended.
                if (loading)
                {
                    status(Describe(p));
                }
            });
            string installer = await Task.Run(() => download(progress, log.Line));
            loading = false;
            log.Installs = AppInstallerDownload.VersionOf(Path.GetFileName(installer))?.ToString();

            // WHY: the app must not vanish under a question the user is reading.
            await Dialogs.WaitUntilNoneOpenAsync();

            // WHY the lock too, and kept until the app has ended: an update may have been started during the download, here or
            // in the CLI. The installer would wait for it and then give up; and from here on none can start any more.
            using var runLock = Activity.CanExit ? EngineCalls.Current.TakeRunLock() : null;
            if (runLock is null)
            {
                const string Why = "drivers are being changed, the installer was not started";
                log.Line(Why);
                AppLogs.Save(log, LogResult.Cancelled, Why);
                return busy;
            }

            status(new SetupStatus(Strings.Get("Portable_Starting"), 1));
            EngineCalls.Current.StartInstaller(installer);
            started();
            log.Line($"Installer started: {Path.GetFileName(installer)} {string.Join(' ', AppInstallerDownload.SilentArguments)}");
            AppLogs.Save(log, LogResult.Unfinished, "the installer was started and this app closed; its next start says what came of it");
            Application.Current.Exit();
            return null;
        }
        catch (Exception ex) when (AppInstall.IsError(ex))
        {
            AppLogs.SaveFailure(log, ex.Message);
            return failed(ex.Message);
        }
    }

    private static SetupStatus Describe(DownloadProgress progress)
    {
        var culture = CultureInfo.CurrentCulture;
        string done = (progress.Bytes / 1048576.0).ToString("0", culture);
        return progress.TotalBytes is > 0 and { } total
            ? new SetupStatus(Strings.Format("Portable_Progress", done, (total / 1048576.0).ToString("0", culture)), Math.Min(1, (double)progress.Bytes / total))
            : new SetupStatus(Strings.Format("Portable_ProgressNoTotal", done), null);
    }
}
