using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Core.Drivers;

namespace Dydus.Sources.AppUpdate;

/// <summary>
/// The DYDUŚ installer of a release, for the portable app's "Install" button and for an update of the installed app: which
/// asset it is, where it may come from, and how it is started.
/// </summary>
public static class AppInstallerDownload
{
    /// <summary>
    /// The release download (<c>github.com/.../releases/download/...</c>) answers with a redirect to GitHub's file
    /// host: <c>release-assets.githubusercontent.com</c> (seen 2026-12-09), <c>objects.githubusercontent.com</c> before.
    /// </summary>
    public static IReadOnlySet<string> Hosts { get; } = new HashSet<string>(
        ["github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>WHY 512 MiB: the installer was 82 MB in December 2026; far larger is not our installer.</summary>
    public const long MaxBytes = 512L << 20;

    /// <summary>
    /// Inno Setup switches: no wizard, no restart, and <c>/LAUNCH=1</c> (DYDUŚ's own) starts the installed app at the
    /// end. The installer waits for this app to close first. WHY message boxes stay on: the app has closed by then, so
    /// an installer that gives up (e.g. another DYDUŚ still running) would otherwise end without a word.
    /// </summary>
    public static IReadOnlyList<string> SilentArguments { get; } = ["/VERYSILENT", "/NORESTART", "/LAUNCH=1"];

    /// <summary>The installer's asset name, as the release build names it: <c>Dydus-0.1.0-setup.exe</c>.</summary>
    public static string FileName(AppVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return $"{ProductInfo.AsciiName}-{version}-setup.exe";
    }

    /// <summary>The version in a name <see cref="FileName"/> made; null for any other name.</summary>
    public static AppVersion? VersionOf(string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        const string Start = ProductInfo.AsciiName + "-", End = "-setup.exe";
        return fileName.Length > Start.Length + End.Length && fileName.StartsWith(Start, StringComparison.Ordinal) && fileName.EndsWith(End, StringComparison.Ordinal)
            ? AppVersion.Parse(fileName[Start.Length..^End.Length])
            : null;
    }

    /// <summary>The installer of <paramref name="release"/>, with the SHA-256 GitHub reports for it.</summary>
    /// <param name="running">This app's version: an older release is not installed (it would read settings and
    /// history a newer version wrote).</param>
    /// <param name="update">An update of the installed app: the same version is refused too.</param>
    /// <exception cref="SourceException">
    /// The release is older than <paramref name="running"/> (or no newer, for an update), has no installer, GitHub gave no SHA-256 for it, or it is
    /// too large.
    /// </exception>
    public static PackageDownload For(AppRelease release, AppVersion running, bool update = false)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(running);
        if (release.Version < running)
        {
            throw new SourceException($"The latest release ({release.Version}) is older than this {ProductInfo.Name} ({running}).");
        }

        if (update && !release.Version.IsNewerThan(running))
        {
            throw new SourceException($"{ProductInfo.Name} {release.Version} is already installed.");
        }

        string name = FileName(release.Version);
        var asset = release.Assets.FirstOrDefault(a => a.Name == name)
            ?? throw new SourceException($"Release {release.Tag} has no {name}.");

        // WHY required: the hash is what ties the file to the release GitHub's API described over HTTPS. Releases are
        // not code-signed yet, so there is no signature to check instead.
        if (asset.Sha256 is null)
        {
            throw new SourceException($"GitHub gave no SHA-256 for {name}.");
        }

        if (asset.Size > MaxBytes)
        {
            throw new SourceException($"{name} is {asset.Size} bytes, more than an installer can be.");
        }

        return new PackageDownload(asset.Url, name, asset.Sha256, Sha1: null);
    }
}
