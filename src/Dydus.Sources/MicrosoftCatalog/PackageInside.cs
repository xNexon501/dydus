using System.Net;
using System.Security.Cryptography;
using Dydus.Core;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// Reads the INF inside a small catalog package during a check. WHY: whoever submits a driver can describe it for a few boards
/// only, while the INF lists thousands (Realtek LAN 1168.31.603.2026: 12 IDs described, 4717 inside), and Windows goes by the INF.
/// <para>
/// Everything stays in memory: no file is written and nothing is run, so it also works without administrator rights. What it
/// finds is only an offer. The install downloads the package again and checks signature, INF and ranking like for any other.
/// </para>
/// </summary>
internal sealed class PackageInside : IDisposable
{
    /// <summary>The largest package that is opened. WHY so small: a check must stay light; Realtek's LAN packages have 0.3 to 0.6 MB.</summary>
    public const int MaxPackageBytes = 2 * 1024 * 1024;

    /// <summary>Realtek's INF for all of its chips has 3.4 MB.</summary>
    private const int MaxInfBytes = 16 * 1024 * 1024;

    private const int Attempts = 2;
    private static readonly TimeSpan _defaultTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private readonly Action<string>? _log;

    /// <param name="timeout">For one attempt; 30 seconds when null.</param>
    public PackageInside(HttpMessageHandler? handler = null, Action<string>? log = null, TimeSpan? timeout = null)
    {
        _timeout = timeout ?? _defaultTimeout;
        handler ??= new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = CatalogClient.ConnectTimeout };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"{ProductInfo.AsciiName}/{ProductInfo.Version}");
        _log = log;
    }

    /// <summary>
    /// What the package's INF says about <paramref name="device"/>, in the form of the catalog's description: with those of
    /// the device's IDs it lists for <paramref name="platform"/>, and none when it does not know the device.
    /// </summary>
    /// <param name="download">From Microsoft's answer: an allowed host and a SHA-256 are already certain.</param>
    /// <exception cref="SourceException">It could not be downloaded, is not what Microsoft published, or holds no single readable INF.</exception>
    public async Task<DriverMetadata> ReadAsync(Guid updateId, string title, PackageDownload download, Device device, TargetPlatform platform, CancellationToken ct)
    {
        byte[] cabinet = await DownloadAsync(download, ct).ConfigureAwait(false);
        if (download.Sha256 is null || !SHA256.HashData(cabinet).AsSpan().SequenceEqual(download.Sha256))
        {
            throw new SourceException($"The package {download.FileName} does not match what Microsoft published.");
        }

        PackageInf inf;
        try
        {
            inf = PackageInf.Read("driver.inf", DriverInf.FromFile(InfFile.Parse(MemoryCabinet.UnpackOnly(cabinet, ".inf", MaxInfBytes))), platform).For(device);
        }
        catch (InfFormatException ex)
        {
            throw new SourceException($"The INF of the package {download.FileName} can't be read: {ex.Message}", ex);
        }

        if (inf.Inf.DriverVersion is not { } version || inf.Inf.DriverDate is not { } date || !PackageCheck.CanBeTheDriver(inf.Inf))
        {
            throw new SourceException($"The INF of the package {download.FileName} is not a driver's.");
        }

        // WHY only the device's own IDs: the rest is thousands of other boards, and this is kept in the cache.
        var listed = inf.HardwareIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<string> own = [.. device.HardwareIds.Concat(device.CompatibleIds).Where(listed.Contains)];
        _log?.Invoke($"looked inside {download.FileName} ({cabinet.Length / 1024} KB): driver {version}, {listed.Count} IDs, {own.Count} of them are {device.DisplayName}'s");
        return new DriverMetadata(updateId, title, [new DriverMetadata.Driver(
            version.ToString(),
            date,
            inf.Inf.Provider,
            Manufacturer: null,
            inf.Inf.Class,
            new Dictionary<string, IReadOnlyList<string>> { [platform.Architecture] = own })]);
    }

    private async Task<byte[]> DownloadAsync(PackageDownload download, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            // WHY not HttpClient's own timeout: it ends with the headers, and a body that stops coming would hold up the whole check.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_timeout);
            try
            {
                using var response = await _http.GetAsync(download.Url, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                {
                    throw new SourceException($"The package {download.FileName} answered HTTP {(int)response.StatusCode}.") { Status = response.StatusCode };
                }

                using var body = await HttpBody.ReadAsync(response.Content, MaxPackageBytes, download.FileName, limit.Token).ConfigureAwait(false);
                return body.ToArray();
            }
            catch (Exception ex) when (CatalogClient.IsTransient(ex, ct))
            {
                if (attempt == Attempts)
                {
                    throw new SourceException($"The package {download.FileName} could not be downloaded: {ex.Message}", ex);
                }
            }
        }
    }

    public void Dispose() => _http.Dispose();
}
