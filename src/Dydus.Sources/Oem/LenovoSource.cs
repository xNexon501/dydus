using System.Net;
using Dydus.Core.Drivers;
using Dydus.Core.Inf;
using Dydus.Sources.Gpu;

namespace Dydus.Sources.Oem;

/// <summary>What a Lenovo catalog gave: the candidates, and how many descriptors had to be skipped.</summary>
public sealed record LenovoLoad(IReadOnlyList<DriverCandidate> Candidates, int Descriptors, int SkippedDescriptors);

/// <summary>Fetches a Lenovo model's catalog and its package descriptors (<see cref="LenovoCatalog"/>).</summary>
public static class LenovoSource
{
    /// <summary>WHY 4: a catalog lists ~50 packages, each one small descriptor; a few at a time keeps the check quick without hammering Lenovo's server.</summary>
    public const int MaxParallel = 4;

    /// <summary>
    /// How long a descriptor is kept. WHY so much longer than other answers: it is kept under the SHA-256 the catalog lists for
    /// it, and the catalog is asked at every check, so a changed descriptor is another entry and this one can't get old. The
    /// limit only clears out descriptors no catalog names any more.
    /// </summary>
    public static readonly TimeSpan DescriptorTtl = TimeSpan.FromDays(60);

    /// <summary>
    /// The driver candidates of the model's catalog, or null when Lenovo has no catalog for the machine type on this
    /// Windows version (404). A descriptor that can't be fetched or doesn't match the catalog's SHA-256 (Lenovo's guide
    /// notes the catalog and the files can be briefly out of step while the catalog is refreshed) is skipped and
    /// counted and logged; only when every descriptor fails is the whole catalog a failure.
    /// </summary>
    /// <param name="biosVersion">The SMBIOS BIOS version, for the descriptors' BIOS conditions; null when unknown.</param>
    /// <param name="deviceIds">The hardware IDs of the scanned devices.</param>
    /// <param name="descriptors">Descriptors of earlier checks; null to fetch every one.</param>
    /// <param name="handler">For tests; null = a real HTTPS connection.</param>
    /// <exception cref="SourceException">The catalog couldn't be fetched or read, or no descriptor could.</exception>
    public static async Task<LenovoLoad?> LoadAsync(
        string machineType,
        TargetPlatform platform,
        string? biosVersion,
        IReadOnlyCollection<string> deviceIds,
        ResponseCache? descriptors,
        Action<string>? log,
        CancellationToken ct,
        HttpMessageHandler? handler = null)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(deviceIds);
        if (LenovoCatalog.CatalogUri(machineType, platform) is not { } catalogUri)
        {
            return null;
        }

        using var http = new VendorHttpClient(LenovoCatalog.SourceName, LenovoCatalog.Hosts, LenovoCatalog.MaxCatalogBytes, handler, log: log);
        var packages = await http.GetBytesAsync(
            catalogUri,
            (status, body) => status == HttpStatusCode.NotFound ? null : LenovoCatalog.Packages(new MemoryStream(body, writable: false)),
            ct,
            parseNotFound: true).ConfigureAwait(false);
        if (packages is null)
        {
            return null;
        }

        int kept = 0;
        using var gate = new SemaphoreSlim(MaxParallel);
        var results = await Task.WhenAll(packages.Select(async package =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                string key = Convert.ToHexStringLower(package.Sha256);

                // WHY the hash of what was kept too: anything running as the user can write there. An entry that is not the
                // descriptor is fetched again.
                if (descriptors?.GetBytes(key) is { } known && LenovoCatalog.IsDescriptorOf(package, known))
                {
                    Interlocked.Increment(ref kept);
                    return LenovoCatalog.Candidates(known, package, platform, biosVersion, deviceIds);
                }

                return await http.GetBytesAsync(
                    package.Descriptor,
                    (_, body) =>
                    {
                        var candidates = LenovoCatalog.Candidates(body, package, platform, biosVersion, deviceIds);
                        descriptors?.SetBytes(key, body);
                        return candidates;
                    },
                    ct).ConfigureAwait(false);
            }
            catch (SourceException ex)
            {
                log?.Invoke($"{LenovoCatalog.SourceName}: skipped {package.Descriptor}: {ex.Message}");
                return null;
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        if (kept > 0)
        {
            log?.Invoke($"{LenovoCatalog.SourceName}: {kept} of {packages.Count} package descriptions known from an earlier check");
        }

        if (packages.Count > 0 && results.All(r => r is null))
        {
            throw new SourceException($"None of the {packages.Count} Lenovo package descriptors could be read.");
        }

        return new LenovoLoad([.. results.Where(r => r is not null).SelectMany(r => r!)], packages.Count, results.Count(r => r is null));
    }
}
