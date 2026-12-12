using Dydus.Core.Gpu;

namespace Dydus.Sources.Gpu;

/// <summary>NVIDIA's driver lookup by PCI device ID (see <see cref="NvidiaLookup"/>).</summary>
public sealed class NvidiaSource : IGpuDriverSource, IDisposable
{
    private static readonly IReadOnlySet<string> _hosts =
        new HashSet<string>([NvidiaLookup.LookupHost], StringComparer.OrdinalIgnoreCase);

    private readonly VendorHttpClient _client;

    // WHY a second client: the lookup must never be redirected to the download host, or the other way round.
    private readonly VendorHttpClient _downloads;
    private readonly int _osBuild;
    private readonly bool _laptop;

    /// <param name="osBuild">The Windows build number, e.g. 26100. NVIDIA picks the package for it.</param>
    /// <param name="laptop">Whether this PC is a laptop. NVIDIA ships separate notebook installers.</param>
    public NvidiaSource(int osBuild, bool laptop, Action<string>? log = null)
        : this(osBuild, laptop, handler: null, log)
    {
    }

    internal NvidiaSource(int osBuild, bool laptop, HttpMessageHandler? handler, Action<string>? log = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(osBuild);
        _client = new VendorHttpClient("NVIDIA", _hosts, NvidiaLookup.MaxResponseBytes, handler, log: log);
        _downloads = new VendorHttpClient("NVIDIA", GpuInstallerDownload.Hosts(GpuVendor.Nvidia), NvidiaLookup.MaxResponseBytes, handler, log: log);
        _osBuild = osBuild;
        _laptop = laptop;
    }

    public GpuVendor Vendor => GpuVendor.Nvidia;

    public async Task<GpuDriverOffer?> FindOfferAsync(PciDeviceId gpu, GpuChannel channel, CancellationToken cancellationToken)
    {
        var uri = NvidiaLookup.RequestUri(gpu, _osBuild, _laptop, channel);

        // WHY parseNotFound: NVIDIA answers a device ID it doesn't know with HTTP 404 and a JSON body whose
        // criteria.overallState is "false" (checked live 2026-11-30); the parser turns that into "no driver".
        var offer = await _client.GetAsync(uri, json => NvidiaLookup.Parse(json, channel), cancellationToken, parseNotFound: true).ConfigureAwait(false);

        // WHY ask the download server: the lookup's answer has no file size, and the user should know before the click
        // that this is about 1 GB.
        return offer?.DownloadUrl is { } url
            ? offer with { SizeBytes = await _downloads.TryGetSizeAsync(url, cancellationToken).ConfigureAwait(false) }
            : offer;
    }

    public void Dispose()
    {
        _client.Dispose();
        _downloads.Dispose();
    }
}
