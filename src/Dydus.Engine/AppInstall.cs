using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Logging;
using Dydus.Sources;
using Dydus.Sources.AppUpdate;
using Dydus.Sources.Download;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// The portable app's "Install" and the installed app's update: downloads a release's installer and starts it. The installer
/// waits for this app to close, installs into Program Files and starts the installed app. Needs an elevated process.
/// </summary>
public static class AppInstall
{
    /// <summary>Under the admin-only <see cref="SecureDirectory.Root"/>: one folder per download.</summary>
    private const string FolderName = "installer";

    /// <summary>The installer's own log, next to it.</summary>
    private const string LogName = "setup.log";

    /// <summary>Whether <paramref name="ex"/> is one of the errors the downloads and <see cref="Start"/> report.</summary>
    public static bool IsError(Exception ex) =>
        ex is SourceException or PackageDownloadException or IOException or UnauthorizedAccessException or Win32Exception;

    /// <summary>The latest release on GitHub; null when none has been published yet.</summary>
    /// <exception cref="SourceException">GitHub could not be asked.</exception>
    public static async Task<AppRelease?> LatestAsync(CancellationToken ct)
    {
        using var source = new AppReleaseSource();
        return await source.GetLatestAsync(ct).ConfigureAwait(false);
    }

    /// <summary>For the portable app: downloads the installer of the latest release and returns its path.</summary>
    /// <exception cref="SourceException">
    /// No release yet, GitHub could not be asked, the release is older than this app, or it has no usable installer.
    /// </exception>
    /// <exception cref="PackageDownloadException">The download failed or the file is not the one GitHub described.</exception>
    /// <exception cref="IOException">The download folder could not be made.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    public static async Task<string> DownloadLatestAsync(IProgress<DownloadProgress>? progress, Action<string>? log, CancellationToken ct) =>
        await DownloadAsync(
            AppInstallerDownload.For(
                await LatestAsync(ct).ConfigureAwait(false) ?? throw new SourceException("No release has been published yet."),
                BackgroundCheck.RunningVersion),
            progress,
            log,
            ct).ConfigureAwait(false);

    /// <summary>
    /// For the installed app: downloads the installer of <paramref name="release"/> and returns its path. WHY not of whatever is
    /// the latest by now: the user said yes to this version.
    /// </summary>
    /// <exception cref="SourceException">The release is not newer than this app, or it has no usable installer.</exception>
    /// <exception cref="PackageDownloadException">The download failed or the file is not the one GitHub described.</exception>
    /// <exception cref="IOException">The download folder could not be made.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    public static async Task<string> DownloadUpdateAsync(AppRelease release, IProgress<DownloadProgress>? progress, Action<string>? log, CancellationToken ct) =>
        await DownloadAsync(AppInstallerDownload.For(release, BackgroundCheck.RunningVersion, update: true), progress, log, ct).ConfigureAwait(false);

    private static async Task<string> DownloadAsync(PackageDownload download, IProgress<DownloadProgress>? progress, Action<string>? log, CancellationToken ct)
    {
        log?.Invoke($"Downloading {download.Url.AbsoluteUri}");
        long started = Stopwatch.GetTimestamp();
        DeleteDownloaded();

        // WHY an admin-only folder: the file is run elevated; in a folder the user can write, anything running as
        // the user could swap it between the hash check and the start.
        var folder = SecureDirectory.CreateUnique(FolderName);
        using var downloader = new PackageDownloader(AppInstallerDownload.Hosts, maxBytes: AppInstallerDownload.MaxBytes);
        string file = await downloader.DownloadAsync(download, folder.FullName, ct, progress).ConfigureAwait(false);
        log?.Invoke(string.Create(
            CultureInfo.InvariantCulture,
            $"Downloaded {new FileInfo(file).Length} bytes in {RunLog.Seconds(Stopwatch.GetElapsedTime(started))}, SHA-256 {Convert.ToHexStringLower(download.Sha256!)} as GitHub names it"));
        return file;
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

        // WHY: this app has ended when something goes wrong there, and only the installer knows what.
        start.ArgumentList.Add("/LOG=" + Path.Combine(start.WorkingDirectory, LogName));
        using var process = Process.Start(start);
    }

    /// <summary>What the installer that was started last wrote, shortened; null when there is nothing.</summary>
    /// <exception cref="IOException">The file can't be read, e.g. the installer still runs.</exception>
    /// <exception cref="UnauthorizedAccessException">The file or its folder can't be opened.</exception>
    internal static string? ReadSetupLog()
    {
        return SetupLogs().MaxBy(f => f.LastWriteTimeUtc) is { } log && SetupLog.Shorten(LogFiles.Read(log.FullName)) is { Length: > 0 } text ? text : null;
    }

    /// <summary>
    /// Whether an installer that was started is still at work: it keeps its log open until it ends. False when that can't be told.
    /// </summary>
    public static bool StillRuns()
    {
        try
        {
            return SetupLogs().Any(IsOpen);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Whether another process has the file open.</summary>
    internal static bool IsOpen(FileInfo file)
    {
        try
        {
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static IReadOnlyList<FileInfo> SetupLogs() => !Directory.Exists(Path.Combine(SecureDirectory.Root, FolderName))
        ? []
        : [.. SecureDirectory.Ensure(FolderName).EnumerateDirectories()
            .Where(SecureDirectory.IsAdminOnly)
            .Select(d => new FileInfo(Path.Combine(d.FullName, LogName)))
            .Where(f => f.Exists)];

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
