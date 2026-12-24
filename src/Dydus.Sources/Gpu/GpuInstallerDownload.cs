using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Sources.Download;

namespace Dydus.Sources.Gpu;

/// <summary>
/// How a GPU vendor's installer is downloaded: which hosts it may come from, the request it needs, and the limits for
/// a file of about 1 GB. No vendor publishes a hash, so every download is <see cref="PackageDownload.SignerOnly"/>:
/// the installer is used only after its Authenticode signer matched the vendor's.
/// </summary>
public static class GpuInstallerDownload
{
    /// <summary>
    /// WHY 4 GiB: the installer unpacks itself on the system drive before it installs, and the new driver is copied
    /// into the DriverStore. Neither vendor publishes how much room that takes, so this is a generous estimate (about
    /// four times a 1 GB installer) that keeps the system drive from filling up halfway through an install.
    /// </summary>
    public const long ReserveBytes = 4L << 30;

    /// <summary>WHY 3 hours: 1 GB at 1 Mbit/s takes a little over 2 hours. A stalled connection ends sooner (idle timeout).</summary>
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromHours(3);

    /// <summary>AMD's download server sends the file only with this Referer (checked 2026-11-29).</summary>
    public static readonly Uri AmdReferer = new("https://www.amd.com/");

    private static readonly IReadOnlySet<string> _nvidiaHosts =
        new HashSet<string>([NvidiaLookup.DownloadHost], StringComparer.OrdinalIgnoreCase);

    /// <summary>Hosts the vendor's installer may be downloaded from, redirects included.</summary>
    /// <exception cref="ArgumentException">A vendor without a download source.</exception>
    public static IReadOnlySet<string> Hosts(GpuVendor vendor) => vendor switch
    {
        GpuVendor.Nvidia => _nvidiaHosts,
        GpuVendor.Amd => AmdManifest.Hosts,
        _ => throw new ArgumentException($"No installer download for {vendor}.", nameof(vendor)),
    };

    /// <summary>The download for <paramref name="offer"/>, saved under the URL's own file name.</summary>
    /// <exception cref="SourceException">The URL is not on the vendor's hosts or doesn't name an .exe file.</exception>
    public static PackageDownload For(GpuDriverOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var url = offer.DownloadUrl ?? throw new SourceException($"{offer.Vendor} offer has no installer URL.");
        if (!url.IsAbsoluteUri
            || url.Scheme != Uri.UriSchemeHttps
            || !url.IsDefaultPort
            || url.UserInfo.Length > 0
            || !Hosts(offer.Vendor).Contains(url.Host))
        {
            throw new SourceException($"{offer.Vendor} installer URL is not allowed: {url}");
        }

        // WHY .exe only: the file is run as the installer. A name that isn't a plain .exe means the vendor changed
        // its packaging, and then the silent switches are unknown too.
        string fileName = Uri.UnescapeDataString(url.Segments[^1]);
        if (fileName.Length is 0 or > 255
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || fileName.Trim('.').Length <= ".exe".Length)
        {
            throw new SourceException($"{offer.Vendor} installer URL doesn't name an .exe file: {url}");
        }

        return new PackageDownload(url, fileName, Sha256: null, Sha1: null)
        {
            SignerOnly = true,
            Referer = offer.Vendor == GpuVendor.Amd ? AmdReferer : null,
        };
    }

    /// <summary>A downloader with the vendor's hosts and the limits for a GPU installer.</summary>
    /// <param name="installsHere">False when the file is only for another PC, so nothing gets unpacked on this one.</param>
    public static PackageDownloader CreateDownloader(GpuVendor vendor, bool installsHere = true) =>
        new(Hosts(vendor), maxBytes: PackageDownloader.VendorMaxBytes, totalTimeout: TotalTimeout, reserveBytes: installsHere ? ReserveBytes : 0);
}
