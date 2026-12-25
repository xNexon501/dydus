using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources;
using Dydus.Sources.Download;
using Dydus.Sources.Intel;
using Dydus.Sources.Oem;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>The driver packages the PC maker lists for this model, as candidates for the ranker.</summary>
/// <param name="Model">The maker's name for the model, e.g. "XPS 13 9340".</param>
/// <param name="NotRead">Set when a part of an otherwise usable catalog could not be read: what is missing.</param>
public sealed record OemCatalog(string Source, string Model, IReadOnlyList<DriverCandidate> Candidates, string? NotRead = null);

/// <summary>
/// The PC makers' own driver catalogs (Dell, HP, Lenovo, ASUS): which maker and model this PC is, fetching and checking
/// the model's catalog, and, per source, where its packages may come from and who must have signed them. The last two also for
/// Intel's own list, whose packages are handled like a PC maker's.
/// </summary>
public static class OemCatalogs
{
    /// <summary>
    /// WHY 16 MiB: Dell's index CAB was 0.45 MB and a model's catalog CAB 0.25 MB, HP's platform list CAB 0.05 MB and a
    /// reference CAB 0.06 MB (2026-12-01).
    /// </summary>
    private const long MaxCatalogBytes = 16L << 20;

    private static readonly TimeSpan _catalogTimeout = TimeSpan.FromMinutes(3);

    /// <summary>The catalog source for this PC, or null when it isn't from a maker DYDUŚ reads (or SMBIOS lacks the model key).</summary>
    public static string? SourceFor(SystemInfo system) => OemMachine.From(system)?.Vendor switch
    {
        OemVendor.Dell => DellCatalog.SourceName,
        OemVendor.Hp => HpCatalog.SourceName,
        OemVendor.Lenovo => LenovoCatalog.SourceName,
        OemVendor.Acer => AcerCatalog.SourceName,
        OemVendor.Asus => AsusCatalog.SourceName,
        _ => null,
    };

    /// <summary>Hosts a source's packages may be downloaded from (every redirect hop included).</summary>
    internal static IReadOnlySet<string> Hosts(string source) => source switch
    {
        DellCatalog.SourceName => DellCatalog.Hosts,
        HpCatalog.SourceName => HpCatalog.Hosts,
        LenovoCatalog.SourceName => LenovoCatalog.Hosts,
        AcerCatalog.SourceName => AcerCatalog.Hosts,
        AsusCatalog.SourceName => AsusCatalog.Hosts,
        IntelDriverList.SourceName => IntelDriverList.Hosts,
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Not a PC maker's catalog."),
    };

    /// <summary>
    /// Who may have signed a source's packages. WHY two for Dell: its catalogs still list packages signed before Dell
    /// moved to the "Dell Technologies Inc." certificate.
    /// </summary>
    internal static IReadOnlyList<ExpectedSigner> PackageSigners(string source) => source switch
    {
        DellCatalog.SourceName => [ExpectedSigner.Dell, ExpectedSigner.DellLegacy],
        HpCatalog.SourceName => [ExpectedSigner.Hp],
        LenovoCatalog.SourceName => [ExpectedSigner.Lenovo],
        AsusCatalog.SourceName => [ExpectedSigner.Asus],
        IntelDriverList.SourceName => [ExpectedSigner.Intel],
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Not a PC maker's catalog."),
    };

    /// <summary>
    /// The catalog of this PC's model, or null when the PC isn't from a maker DYDUŚ reads (or SMBIOS lacks the model
    /// key) or the maker lists no catalog for the model.
    /// </summary>
    /// <param name="system">The PC the dump describes (a saved dump from another PC works too: the catalogs are public).</param>
    /// <param name="deviceIds">The hardware IDs of the devices being checked (Lenovo names some devices by a part of the ID).</param>
    /// <exception cref="SourceException">The catalog couldn't be fetched, wasn't signed as expected, or can't be read.</exception>
    public static async Task<OemCatalog?> LoadAsync(
        SystemInfo system,
        TargetPlatform platform,
        IReadOnlyCollection<string> deviceIds,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(deviceIds);
        // WHY not Acer: its catalog names one whole-model pack per Windows version, no drivers (see AcerPacks).
        if (OemMachine.From(system) is not { } machine || SourceFor(system) is not { } source || machine.Vendor == OemVendor.Acer)
        {
            return null;
        }

        if (machine.Vendor == OemVendor.Lenovo)
        {
            return await LoadLenovoAsync(machine.Id, system, platform, deviceIds, log, ct).ConfigureAwait(false);
        }

        if (machine.Vendor == OemVendor.Asus)
        {
            // WHY no work folder and no signature here: the answer is read in memory. Its trust is HTTPS to ASUS' host, and it only
            // proposes: the package's SHA-256, ASUS' signature and Microsoft's on the driver are checked before anything is used.
            var asus = await AsusCatalog.FetchAsync(machine.Id, platform, log, ct).ConfigureAwait(false);
            log?.Invoke(asus is null ? $"{source}: nothing listed for {machine.Id} on this Windows version" : $"{source}: {asus.Count} driver entries for {machine.Id}");
            return asus is null ? null : new OemCatalog(source, machine.Id, asus);
        }

        DirectoryInfo? work = null;
        try
        {
            // WHY admin-only when elevated: the update that follows in the same process installs what this catalog
            // names, so nothing else may swap the unpacked XML between the signature check and reading it.
            work = Elevation.IsElevated() ? SecureDirectory.CreateUnique("work") : Directory.CreateTempSubdirectory("dydus-");
            using var downloader = new PackageDownloader(Hosts(source), maxBytes: MaxCatalogBytes, idleTimeout: PackageDownloader.CheckIdleTimeout, totalTimeout: _catalogTimeout);
            var fetch = new Fetcher(downloader, work.FullName, source, log);
            return machine.Vendor == OemVendor.Dell
                ? await LoadDellAsync(fetch, machine.Id, platform, ct).ConfigureAwait(false)
                : await LoadHpAsync(fetch, machine.Id, system, platform, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (SourceException or OperationCanceledException))
        {
            // WHY every exception: the maker's catalog is one source among several; whatever goes wrong with it (a
            // work folder that can't be made, a signature API error) becomes a note, never a failed check.
            throw new SourceException(ex.Message, ex);
        }
        finally
        {
            try
            {
                work?.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Could not delete {work!.FullName}: {ex.Message}");
            }
        }
    }

    private static async Task<OemCatalog?> LoadDellAsync(Fetcher fetch, string systemId, TargetPlatform platform, CancellationToken ct)
    {
        // WHY no hash for the index: nothing names one; its Authenticode signature is checked instead.
        var indexDownload = new PackageDownload(DellCatalog.IndexUri, "CatalogIndexPC.cab", null, null) { SignerOnly = true };
        DellPlatformCatalog? platformCatalog;
        using (var index = await fetch.XmlAsync(indexDownload, "index", ExpectedSigner.Dell, ct).ConfigureAwait(false))
        {
            platformCatalog = DellCatalog.FindPlatform(index, systemId);
        }

        if (platformCatalog is null)
        {
            fetch.Log($"no catalog for system {systemId}");
            return null;
        }

        using var model = await fetch.XmlAsync(platformCatalog.Download, "model", ExpectedSigner.Dell, ct).ConfigureAwait(false);
        var candidates = DellCatalog.Candidates(model, systemId, platform);
        fetch.Log($"{candidates.Count} driver entries for {platformCatalog.Model}");
        return new OemCatalog(DellCatalog.SourceName, platformCatalog.Model, candidates);
    }

    private static async Task<OemCatalog?> LoadHpAsync(Fetcher fetch, string boardId, SystemInfo system, TargetPlatform platform, CancellationToken ct)
    {
        // WHY no hashes: HP names none for its reference files; their Authenticode signature is checked instead.
        var listDownload = new PackageDownload(HpCatalog.PlatformListUri, "platformList.cab", null, null) { SignerOnly = true };
        HpReference? reference;
        using (var list = await fetch.XmlAsync(listDownload, "list", ExpectedSigner.Hp, ct).ConfigureAwait(false))
        {
            reference = HpCatalog.Reference(list, boardId, platform);
        }

        if (reference is null)
        {
            fetch.Log($"no reference file for board {boardId} on this Windows version");
            return null;
        }

        var referenceDownload = new PackageDownload(reference.Uri, Path.GetFileName(reference.Uri.AbsolutePath), null, null) { SignerOnly = true };
        using var xml = await fetch.XmlAsync(referenceDownload, "model", ExpectedSigner.Hp, ct).ConfigureAwait(false);
        var candidates = HpCatalog.Candidates(xml, platform, reference);

        // WHY the SMBIOS product name: one HP board serves several models, and the reference file lists them all.
        string model = system.SystemProductName is { Length: > 0 } name ? name : $"board {boardId}";
        fetch.Log($"{candidates.Count} driver entries for {model}");
        return new OemCatalog(HpCatalog.SourceName, model, candidates);
    }

    /// <summary>
    /// WHY no work folder and no signature here: Lenovo's catalog and descriptors are plain XML read in memory; their
    /// trust is HTTPS to Lenovo's host plus the SHA-256 chain catalog -> descriptor -> package (the package's Lenovo
    /// signature is checked before it is used).
    /// </summary>
    private static async Task<OemCatalog?> LoadLenovoAsync(
        string machineType,
        SystemInfo system,
        TargetPlatform platform,
        IReadOnlyCollection<string> deviceIds,
        Action<string>? log,
        CancellationToken ct)
    {
        void Log(string message) => log?.Invoke($"{LenovoCatalog.SourceName}: {message}");

        // WHY one deadline over all requests: a catalog means ~50 descriptor requests, each with its own 30 s timeout
        // and one retry; a server that stalls them must not hold the check for many minutes.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_catalogTimeout);
        try
        {
            var load = await LenovoSource.LoadAsync(machineType, platform, system.BiosVersion, deviceIds, ResponseCache.Default("lenovo", LenovoSource.DescriptorTtl), log, deadline.Token).ConfigureAwait(false);
            if (load is null)
            {
                Log($"no catalog for machine type {machineType} on this Windows version");
                return null;
            }

            // WHY the SMBIOS family: Lenovo's product name is the machine type and model number ("20XWCTO1WW"); the
            // family carries the name people know ("ThinkPad X1 Carbon Gen 9").
            string model = system.SystemFamily is { Length: > 0 } family ? family : $"machine type {machineType}";
            Log($"{load.Candidates.Count} driver entries for {model}");
            string? notRead = load.SkippedDescriptors == 0 ? null
                : $"{load.SkippedDescriptors} of {load.Descriptors} package descriptions couldn't be read or didn't match Lenovo's catalog, so their drivers were not checked.";
            return new OemCatalog(LenovoCatalog.SourceName, model, load.Candidates, notRead);
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new SourceException($"Lenovo's catalog took longer than {_catalogTimeout.TotalMinutes:0} minutes.", ex);
        }
        catch (Exception ex) when (ex is not (SourceException or OperationCanceledException))
        {
            throw new SourceException(ex.Message, ex);
        }
    }

    private sealed class Fetcher(PackageDownloader downloader, string work, string source, Action<string>? log)
    {
        public void Log(string message) => log?.Invoke($"{source}: {message}");

        /// <summary>
        /// Downloads a catalog CAB, checks its signature, unpacks its one file and opens it for reading. The returned
        /// stream holds the file open without sharing write access, so it can't change while it is read.
        /// </summary>
        public async Task<FileStream> XmlAsync(PackageDownload download, string name, ExpectedSigner signer, CancellationToken ct)
        {
            Log($"fetching {download.Url}");
            string dir = Directory.CreateDirectory(Path.Combine(work, name)).FullName;
            string cab = await downloader.DownloadAsync(download, dir, ct).ConfigureAwait(false);
            using var held = new FileStream(cab, FileMode.Open, FileAccess.Read, FileShare.Read);
            var check = SignatureVerifier.VerifyFile(cab);
            if (!check.IsTrusted)
            {
                throw new PackageVerificationException($"{download.FileName}: {check.Describe()}");
            }

            if (signer.Mismatch(check) is { } mismatch)
            {
                throw new PackageVerificationException($"{download.FileName}: {mismatch}");
            }

            string unpacked = Directory.CreateDirectory(Path.Combine(dir, "x")).FullName;
            var files = CabinetExtractor.Extract(cab, unpacked);
            if (files.Count != 1)
            {
                throw new PackageVerificationException($"{download.FileName} holds {files.Count} files, expected one catalog.");
            }

            return new FileStream(Path.Combine(unpacked, files[0]), FileMode.Open, FileAccess.Read, FileShare.Read);
        }
    }
}
