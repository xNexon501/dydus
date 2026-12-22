using System.ComponentModel;
using System.Diagnostics;
using Dydus.Sources;
using Dydus.Sources.AppUpdate;
using Dydus.Sources.Download;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// The portable app's "Install": downloads the latest release's installer and starts it. The installer waits for this
/// app to close, installs into Program Files and starts the installed app. Needs an elevated process.
/// </summary>
public static class AppInstall
{
    /// <summary>Under the admin-only <see cref="SecureDirectory.Root"/>: one folder per download.</summary>
    private const string FolderName = "installer";

    /// <summary>Whether <paramref name="ex"/> is one of the errors <see cref="DownloadAsync"/> and <see cref="Start"/> report.</summary>
    public static bool IsError(Exception ex) =>
        ex is SourceException or PackageDownloadException or IOException or UnauthorizedAccessException or Win32Exception;

    /// <summary>Downloads the installer of the latest release and returns its path.</summary>
    /// <exception cref="SourceException">
    /// No release yet, GitHub could not be asked, the release is older than this app, or it has no usable installer.
    /// </exception>
    /// <exception cref="PackageDownloadException">The download failed or the file is not the one GitHub described.</exception>
    /// <exception cref="IOException">The download folder could not be made.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    public static async Task<string> DownloadAsync(IProgress<DownloadProgress>? progress, CancellationToken ct)
    {
        AppRelease? release;
        using (var source = new AppReleaseSource())
        {
            release = await source.GetLatestAsync(ct).ConfigureAwait(false);
        }

        var download = AppInstallerDownload.For(
            release ?? throw new SourceException("No release has been published yet."),
            BackgroundCheck.RunningVersion);
        DeleteDownloaded();

        // WHY an admin-only folder: the file is run elevated; in a folder the user can write, anything running as
        // the user could swap it between the hash check and the start.
        var folder = SecureDirectory.CreateUnique(FolderName);
        using var downloader = new PackageDownloader(AppInstallerDownload.Hosts, maxBytes: AppInstallerDownload.MaxBytes);
        return await downloader.DownloadAsync(download, folder.FullName, ct, progress).ConfigureAwait(false);
    }

    /// <summary>
    /// Starts the installer silently. The caller exits right after: the installer waits up to a minute for DYDUŚ to
    /// close and gives up when it doesn't.
    /// </summary>
    /// <exception cref="Win32Exception">It could not be started.</exception>
    public static void Start(string installer)
    {
        ArgumentException.ThrowIfNullOrEmpty(installer);

        // WHY no shell: this process is elevated, so the installer starts elevated without another UAC prompt, and
        // ArgumentList passes each switch as one argument.
        var start = new ProcessStartInfo(installer)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(installer)!,
        };
        foreach (string argument in AppInstallerDownload.SilentArguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start);
    }

    /// <summary>
    /// Deletes downloaded installers, best effort: one still running (the installed app is started before the
    /// installer ends) stays until the next time.
    /// </summary>
    public static void DeleteDownloaded()
    {
        if (!Directory.Exists(Path.Combine(SecureDirectory.Root, FolderName)))
        {
            return;
        }

        // WHY each folder is asked too: one that somebody else can change could turn into a link while it is deleted.
        foreach (var old in SecureDirectory.Ensure(FolderName).EnumerateDirectories().Where(SecureDirectory.IsAdminOnly))
        {
            try
            {
                old.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use or locked: next time.
            }
        }
    }
}
