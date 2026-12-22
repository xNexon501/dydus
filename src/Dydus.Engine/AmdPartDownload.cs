using Dydus.Core.Gpu;
using Dydus.Core.History;
using Dydus.Sources;
using Dydus.Sources.Download;
using Dydus.Sources.Gpu;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>What only AMD's own package can bring: parts to bring back, AMD Software, and that package.</summary>
/// <param name="Parts">The options of the parts and of the app.</param>
/// <param name="Offer">The package of the installed release; null when there is none to download.</param>
/// <param name="Error">Why AMD could not be asked; null with no offer means AMD does not offer the installed release any more.</param>
public sealed record AmdPartOffer(IReadOnlyList<GpuOption> Parts, GpuDriverOffer? Offer, string? Error);

/// <summary>What a downloaded package of AMD's has for this run.</summary>
/// <param name="AddPart">Adds a part to Windows; true when a restart finishes it.</param>
/// <param name="InstallApp">Installs AMD Software (<see cref="GpuOptionCalls"/>); null when nobody asked for it.</param>
internal sealed record AmdFetched(Func<AmdPart, bool> AddPart, Func<AmdAppResult>? InstallApp);

/// <summary>
/// Brings AMD Software without a driver install, and brings back an AMD part that another program removed, so that DYDUŚ has no copy of it: AMD's package of the installed
/// release is downloaded once more. WHY only that very release: AMD builds the parts with the driver, and a part of
/// another one was never tested with it. AMD lists only its current packages, so an older release can't be had.
/// </summary>
public static class AmdPartDownload
{
    /// <summary>
    /// Null when none of the changes needs a download. Asks AMD only when one does. Never throws for what AMD or the
    /// network answers: that becomes <see cref="AmdPartOffer.Error"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static async Task<AmdPartOffer?> FindAsync(GpuDevice card, IReadOnlyList<GpuOptionChange> changes, InstallHistory history, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(card);
        IReadOnlyList<GpuOption> parts;
        try
        {
            parts = Missing(card, changes, history, AmdParts.Find);
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex))
        {
            // The run says what is wrong with the part.
            return null;
        }

        if (parts.Count == 0)
        {
            return null;
        }

        string? installed = DriverKey.ReadString(card.Device.InstanceId, GpuChecker.AmdReleaseValue);
        try
        {
            using var amd = new AmdSource();
            foreach (var channel in (GpuChannel[])[GpuChannel.Recommended, GpuChannel.Optional])
            {
                if (await amd.FindOfferAsync(card.Id, channel, ct).ConfigureAwait(false) is { } offer && IsRelease(offer, installed))
                {
                    return new AmdPartOffer(parts, offer, null);
                }
            }

            return new AmdPartOffer(parts, null, null);
        }
        catch (SourceException ex)
        {
            return new AmdPartOffer(parts, null, ex.Message);
        }
    }

    /// <summary>AMD Software when it is to be installed, and the parts to bring back that are not in Windows and that DYDUŚ did not remove, so it has no copy.</summary>
    internal static IReadOnlyList<GpuOption> Missing(GpuDevice card, IReadOnlyList<GpuOptionChange> changes, InstallHistory history, Func<AmdPart, string?> findPart) =>
        [.. changes
            .Where(c => c.Apply
                ? c.Option == GpuOption.AmdSoftware
                : AmdPart.Of(c.Option) is { } part
                    && GpuOptionRun.LastChange(history, c.Option, card.Device.InstanceId) is null
                    && findPart(part) is null)
            .Select(c => c.Option)];

    /// <summary>WHY the internal build and not 26.11.2: several driver branches share one marketing version.</summary>
    internal static bool IsRelease(GpuDriverOffer offer, string? installed) =>
        !string.IsNullOrWhiteSpace(installed) && string.Equals(offer.InternalBuild?.Trim(), installed.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Downloads and checks the package, and unpacks the parts from it, and AMD Software when it is asked for.
    /// </summary>
    /// <param name="withApp">AMD Software is to be installed. One that can't be used fails alone, the parts don't need it.</param>
    /// <param name="folder">A new, empty, admin-only folder. It has to stay until the results were used.</param>
    /// <exception cref="PackageVerificationException">The package is not AMD's, or not the installed release.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled, or the download timed out.</exception>
    internal static async Task<AmdFetched> FetchAsync(GpuDevice card, GpuDriverOffer offer, bool withApp, string folder, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        // WHY again: the driver may have changed since the question (another tool, Windows Update).
        if (!IsRelease(offer, DriverKey.ReadString(card.Device.InstanceId, GpuChecker.AmdReleaseValue)))
        {
            throw new PackageVerificationException($"the graphics driver is no longer release {offer.InternalBuild}");
        }

        progress?.Report(new DownloadStarted(0, 1, card.Device));
        using var downloader = GpuInstallerDownload.CreateDownloader(offer.Vendor);
        var bytes = progress is null ? null : new Updater.InlineProgress<DownloadProgress>(p => progress.Report(new DownloadProgressed(0, p)));
        var download = GpuInstallerDownload.For(offer);
        string installer = await downloader.DownloadAsync(download, folder, ct, bytes).ConfigureAwait(false);
        progress?.Report(new DownloadFinished(0, download, new FileInfo(installer).Length));

        // WHY held open from the check until it is unpacked: the file that is used is the file that was checked.
        progress?.Report(new VerifyStarted(0));
        using var pin = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (GpuUpdater.InstallerProblem(installer, offer) is { } problem)
        {
            throw new PackageVerificationException(problem);
        }

        progress?.Report(new GpuPackageExtracting(card.Device));
        string package = Directory.CreateDirectory(Path.Combine(folder, "package")).FullName;
        var files = SelfExtractingArchive.ExtractWhere(pin, path => AmdDriverPackage.IsForParts(path) || (withApp && AmdDriverPackage.IsAppInstaller(path)), package, ct);
        var infs = PackageVerifier.ReadInfs(package, files, AmdParts.Platform(), out _);
        if (!infs.Any(i => AmdDriverPackage.ReleaseMismatch(i.Inf.File, offer.InternalBuild) is null))
        {
            throw new PackageVerificationException($"AMD's package is not the installed release {offer.InternalBuild}");
        }

        var app = withApp ? AmdSoftware.Installer(package, files, Path.Combine(folder, "app"), offer.InternalBuild, progress, ct) : null;
        progress?.Report(new PackageVerified(0, Path.GetFileName(installer), ExpectedSigner.Amd.CommonName));
        return new AmdFetched(
            part => AmdParts.AddFrom(part, Path.GetDirectoryName(Path.Combine(package, part.FindInf(files) ?? throw new IOException("AMD's package does not have that part")))!),
            app);
    }
}
