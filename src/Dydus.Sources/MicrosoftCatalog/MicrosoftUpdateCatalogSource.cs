using System.Collections.Concurrent;
using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// Microsoft Update Catalog, a supplement to Windows Update with many more driver versions. Searches by hardware ID, sorted newest first,
/// then reads the details page of the most promising updates for their supported hardware IDs and
/// architecture. Read-only: nothing is downloaded besides HTML pages.
/// </summary>
public sealed class MicrosoftUpdateCatalogSource : IDriverSource, IDisposable
{
    public const string SourceName = "Microsoft Update Catalog";

    /// <summary>
    /// Hardware IDs searched per device, most specific first, stopping at the first one with results.
    /// WHY only 2: the catalog allows ~18 requests per 5 minutes (see <see cref="CatalogQuota"/>), and the
    /// ID with REV usually finds nothing while the next one (with SUBSYS) does.
    /// </summary>
    internal const int MaxQueriesPerDevice = 2;

    /// <summary>Details pages read per device. Each costs one request, so only the most promising row.</summary>
    internal const int MaxDetailsPerDevice = 1;

    /// <summary>The most catalog requests one device's lookup sends.</summary>
    public const int MaxRequestsPerDevice = MaxQueriesPerDevice + MaxDetailsPerDevice;

    /// <summary>Driver classes where an outdated OEM driver matters most (by class name, as SetupAPI reports it).</summary>
    private static readonly HashSet<string> _priorityClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Net", "Display", "MEDIA", "Bluetooth",
    };

    /// <summary>
    /// Hosts the catalog's download dialog may send packages from. Only the one seen live (2026-11-29); another
    /// host is added only after seeing it in a real answer.
    /// </summary>
    public static readonly IReadOnlySet<string> DownloadHosts =
        new HashSet<string>(["catalog.s.download.windowsupdate.com"], StringComparer.OrdinalIgnoreCase);

    private readonly CatalogClient _client;

    // Within one run, each unique query and update is fetched once even when many devices share it.
    private readonly ConcurrentDictionary<string, Task<IReadOnlyList<CatalogSearchRow>>> _searches = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, Task<CatalogUpdateDetails?>> _details = new();

    /// <param name="quota">Request budget shared across runs (<see cref="CatalogQuota.Default"/>); in memory when null.</param>
    /// <param name="log">Receives one line per request and per busy page (for --verbose).</param>
    /// <param name="waitForQuota">
    /// Null (a check): a request past the budget throws <see cref="SourceQuotaException"/> at once. Set (an install the
    /// user started): called with how long to wait until a request is free again, then the request is sent. A busy
    /// answer still throws.
    /// </param>
    public MicrosoftUpdateCatalogSource(
        ResponseCache? cache = null,
        CatalogQuota? quota = null,
        Action<string>? log = null,
        Func<TimeSpan, CancellationToken, Task>? waitForQuota = null)
        : this(new CatalogClient(cache: cache, quota: quota, log: log, waitForQuota: waitForQuota))
    {
    }

    internal MicrosoftUpdateCatalogSource(CatalogClient client)
    {
        _client = client;
    }

    public string Name => SourceName;

    public async Task<IReadOnlyList<DriverCandidate>> FindCandidatesAsync(Device device, TargetPlatform platform, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(platform);

        var rows = new Dictionary<Guid, (CatalogSearchRow Row, int? MinBuild)>();
        string? foundBy = null;
        foreach (string query in QueryIds(device))
        {
            foreach (var row in await SearchAsync(query, cancellationToken).ConfigureAwait(false))
            {
                rows.TryAdd(row.UpdateId, (row, CatalogProducts.MinBuild(row.Products)));
            }

            if (rows.Count > 0)
            {
                foundBy = query;
                break;
            }
        }

        var selected = SelectForDetails(rows.Values, device, platform);
        if (selected.Count == 0)
        {
            return foundBy is not null && NotNewerFromSearch(rows.Values, foundBy, device, platform) is { } notNewer ? [notNewer] : [];
        }

        var details = await Task.WhenAll(selected.Select(r => DetailsAsync(r.Row.UpdateId, cancellationToken))).ConfigureAwait(false);

        var candidates = new List<DriverCandidate>(details.Length);
        for (int i = 0; i < details.Length; i++)
        {
            if (details[i] is { } d && ToCandidate(d, selected[i].Row, selected[i].MinBuild) is { } candidate)
            {
                candidates.Add(candidate);
            }
        }

        return candidates;
    }

    /// <summary>
    /// The package file of a catalog update (<see cref="DriverCandidate.Id"/>), with its hashes. One request from the
    /// catalog budget. WHY exactly one file: driver updates in the catalog are a single CAB, and an update with
    /// more files is not something the installer knows how to handle.
    /// </summary>
    /// <exception cref="SourceException">The dialog can't be read, or doesn't describe exactly one allowed file.</exception>
    public async Task<PackageDownload> GetDownloadAsync(Guid updateId, CancellationToken cancellationToken)
    {
        string id = updateId.ToString("D", CultureInfo.InvariantCulture);
        string json = $$"""[{"size":0,"languages":"","uidInfo":"{{id}}","updateID":"{{id}}"}]""";
        var files = await _client.PostFormAsync(
            "DownloadDialog.aspx",
            [new KeyValuePair<string, string>("updateIDs", json)],
            html => CatalogParser.ParseDownloadDialog(html, updateId),
            cancellationToken).ConfigureAwait(false);
        return files.Count == 1
            ? files[0]
            : throw new SourceException($"Microsoft Update Catalog update {id} has {files.Count} files; only single-file driver packages are supported.");
    }

    /// <summary>
    /// The catalog update that carries exactly this driver: found by searching <paramref name="hardwareId"/>, a
    /// row with <paramref name="version"/>, and a details page that lists that ID for this platform. WHY: Windows
    /// Update offers drivers without a download URL, so its offers are installed through the same package from
    /// the catalog. Null when the catalog has no such package (the offer then stays view-only). Up to two
    /// requests from the catalog budget.
    /// </summary>
    public async Task<DriverCandidate?> FindExactAsync(
        string hardwareId,
        DriverVersion version,
        TargetPlatform platform,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(hardwareId);
        ArgumentNullException.ThrowIfNull(platform);
        if (hardwareId.IndexOfAny(['{', '}']) >= 0)
        {
            return null;
        }

        var row = (await SearchAsync(hardwareId, cancellationToken).ConfigureAwait(false))
            .Select(r => (Row: r, MinBuild: CatalogProducts.MinBuild(r.Products)))
            .Where(r => r.MinBuild is { } b && b <= platform.Build && VersionOf(r.Row.Version, r.Row.Title) == version)
            .OrderByDescending(r => r.Row.LastUpdated)
            .FirstOrDefault();
        if (row.Row is null || await DetailsAsync(row.Row.UpdateId, cancellationToken).ConfigureAwait(false) is not { } details)
        {
            return null;
        }

        return ToCandidate(details, row.Row, row.MinBuild) is { } candidate
            && candidate.Version == version
            && candidate.HardwareIds.Contains(hardwareId, StringComparer.OrdinalIgnoreCase)
            && (candidate.Architectures.Count == 0 || candidate.Architectures.Contains(platform.Architecture, StringComparer.OrdinalIgnoreCase))
            ? candidate
            : null;
    }

    /// <summary>
    /// The devices worth spending the catalog's small request budget on, most valuable first: devices
    /// without a driver or with a problem, then devices with a third-party (<c>oem*.inf</c>) driver in
    /// network, display, audio and Bluetooth classes, then other third-party drivers. WHY no inbox drivers:
    /// Windows Update already covers them and a catalog search per device is too expensive. WHY no devices without an ID
    /// to search for (the Bluetooth services of connected headphones): nothing would be asked about them, so they would
    /// only stand first in the list of what is being checked.
    /// </summary>
    public static IReadOnlyList<Device> BudgetOrder(IEnumerable<Device> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return devices
            .Select(d => (Device: d, Tier: BudgetTier(d)))
            .Where(x => x.Tier is not null && QueryIds(x.Device).Count > 0)
            .OrderBy(x => x.Tier)
            .Select(x => x.Device)
            .ToList();
    }

    private static int? BudgetTier(Device device)
    {
        if (device.Driver is null || device.ProblemCode is > 0)
        {
            return 0;
        }

        if (device.Driver.InfPath is not { } inf || !inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return device.ClassName is { } cls && _priorityClasses.Contains(cls) ? 1 : 2;
    }

    /// <summary>
    /// The catalog indexes the IDs as written in INF files. With a driver installed, the ID it matched on is
    /// exactly such an ID, and newer packages of the same driver list it too, so it is searched first; the
    /// device's most specific ID comes second. Without a known match, the most specific IDs go first (the
    /// one with REV usually finds nothing, the next one does). IDs less specific than the installed match
    /// are never searched: anything found only through them would be rejected as a less specific match.
    /// WHY no IDs with braces (<c>BTHENUM\{guid}...</c>, <c>VMBUS\{guid}</c>): the catalog search answers them
    /// with the same empty page it uses when rate-limiting, every time (checked 2026-11-29), so they can
    /// never find anything and would only cost requests.
    /// </summary>
    internal static IReadOnlyList<string> QueryIds(Device device)
    {
        var ids = DriverRanker.UsableIds(device);
        IEnumerable<string> ordered = DriverRanker.InstalledMatchIndex(device) is { } installed && installed < ids.Count
            ? ids.Skip(installed).Take(1).Concat(ids.Take(installed))
            : ids;
        return ordered
            .Where(id => id.IndexOfAny(['{', '}']) < 0)
            .Take(MaxQueriesPerDevice)
            .ToList();
    }

    /// <summary>
    /// Picks which search rows are worth a details request: only rows that could be an update. WHY pre-filter here when
    /// the ranker decides anyway: each row costs a request, and rows for another OS or with a version that isn't newer
    /// can't win. Empty when no row is newer than the installed driver (see <see cref="NotNewerFromSearch"/>).
    /// </summary>
    internal static List<(CatalogSearchRow Row, int? MinBuild)> SelectForDetails(
        IEnumerable<(CatalogSearchRow Row, int? MinBuild)> rows, Device device, TargetPlatform platform)
    {
        var installed = DriverVersion.ParseOrNull(device.Driver?.Version);
        return Fitting(rows, platform)
            .Where(r => device.Driver is null || (installed is { } iv && r.Version > iv))
            .Take(MaxDetailsPerDevice)
            .Select(r => (r.Row, r.MinBuild))
            .ToList();
    }

    /// <summary>
    /// For a device with a driver when no search row is newer: the newest row for this Windows as a candidate made
    /// from the search alone, so the ranker reports the device as up to date instead of "nothing found". It names the
    /// searched ID as its hardware ID and this PC's architecture, which the details page would have confirmed.
    /// WHY without the details page: it would cost one more request from the catalog's small budget (about 18 per 5
    /// minutes) only to tell "up to date" from "not found", and most devices are up to date. Such a candidate can never
    /// become an offer: its version is not newer than the installed driver, and the ranker never offers that.
    /// Accepted limits: the catalog's search is a text search, so the row may belong to another device that shares the
    /// searched text, and then a device the catalog has nothing for shows as up to date instead of "no update offered"
    /// (neither offers anything). Its date is the row's "last updated" date in the catalog, not the driver date, which
    /// only the details page has.
    /// Null for a device without a driver (every fitting row is read then) or when no row fits this Windows.
    /// </summary>
    internal static DriverCandidate? NotNewerFromSearch(
        IEnumerable<(CatalogSearchRow Row, int? MinBuild)> rows, string searchedId, Device device, TargetPlatform platform)
    {
        if (device.Driver is null || Fitting(rows, platform).FirstOrDefault() is not { Version: { } version } newest)
        {
            return null;
        }

        var installed = DriverVersion.ParseOrNull(device.Driver.Version);
        if (installed is { } iv && version > iv)
        {
            // Not reached through FindCandidatesAsync (such a row gets its details page); kept so this can't offer anything.
            return null;
        }

        return new DriverCandidate
        {
            Source = SourceName,
            Id = newest.Row.UpdateId.ToString("D", CultureInfo.InvariantCulture),
            Title = newest.Row.Title,
            Version = version,
            Date = newest.Row.LastUpdated ?? DateOnly.MinValue,
            Architectures = [platform.Architecture],
            MinOsBuild = newest.MinBuild,
            HardwareIds = [searchedId],
            SizeBytes = newest.Row.SizeBytes,
        };
    }

    /// <summary>Rows for this Windows build with a known version, newest first.</summary>
    private static List<(CatalogSearchRow Row, int? MinBuild, DriverVersion? Version)> Fitting(
        IEnumerable<(CatalogSearchRow Row, int? MinBuild)> rows, TargetPlatform platform) =>
        rows
            .Where(r => r.MinBuild is { } b && b <= platform.Build)
            .Select(r => (r.Row, r.MinBuild, Version: VersionOf(r.Row.Version, r.Row.Title)))
            .Where(r => r.Version is not null)
            .OrderByDescending(r => r.Version)
            .ThenByDescending(r => r.Row.LastUpdated)
            .ToList();

    private Task<IReadOnlyList<CatalogSearchRow>> SearchAsync(string hardwareId, CancellationToken cancellationToken) =>
        _searches.GetOrAdd(hardwareId, id => SearchOrSkipAsync(id, cancellationToken));

    private async Task<IReadOnlyList<CatalogSearchRow>> SearchOrSkipAsync(string hardwareId, CancellationToken cancellationToken)
    {
        try
        {
            // Sorted by date, newest first: the search is fuzzy and capped at 1000 rows, so the first
            // page (25 rows) has to hold the newest packages.
            return await _client.GetAsync(
                SearchUrl(hardwareId),
                CatalogParser.ParseSearch,
                cancellationToken).ConfigureAwait(false);
        }
        catch (CatalogRequestSkippedException)
        {
            // WHY no results instead of an error: this query can't be answered right now, so the device
            // moves on to its next hardware ID like after an empty search.
            return [];
        }
    }

    internal static string SearchUrl(string hardwareId) =>
        $"Search.aspx?q={Uri.EscapeDataString(hardwareId)}&scol=DateComputed&sdir=desc";

    private Task<CatalogUpdateDetails?> DetailsAsync(Guid updateId, CancellationToken cancellationToken) =>
        _details.GetOrAdd(updateId, id => DetailsOrSkipAsync(id, cancellationToken));

    /// <summary>Null when the catalog no longer serves the update: that row is just left out.</summary>
    private async Task<CatalogUpdateDetails?> DetailsOrSkipAsync(Guid updateId, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.GetAsync(
                $"ScopedViewInline.aspx?updateid={updateId.ToString("D", CultureInfo.InvariantCulture)}",
                html => CatalogParser.ParseDetails(html, updateId),
                cancellationToken).ConfigureAwait(false);
        }
        catch (CatalogRequestSkippedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The version field, or the version at the end of the title when the field says "n/a". WHY: older catalog
    /// entries have no version field ("Realtek - Net - 1168.10.720.2022"), and skipping them could hide an
    /// update. The real version is read again from the package INF before anything is installed.
    /// </summary>
    internal static DriverVersion? VersionOf(string field, string title) =>
        DriverVersion.ParseOrNull(field) ?? UpdateTitle.Version(title);

    private static DriverCandidate? ToCandidate(CatalogUpdateDetails details, CatalogSearchRow row, int? minBuild)
    {
        if ((VersionOf(details.Version, details.Title) ?? UpdateTitle.Version(row.Title)) is not { } version)
        {
            return null;
        }

        return new DriverCandidate
        {
            Source = SourceName,
            Id = details.UpdateId.ToString("D", CultureInfo.InvariantCulture),
            Title = details.Title,
            Version = version,
            Date = details.Date,
            Provider = details.Provider,
            Manufacturer = details.Manufacturer,
            Class = details.DriverClass,
            Architectures = details.Architectures,
            MinOsBuild = minBuild,
            HardwareIds = details.HardwareIds,
            SizeBytes = row.SizeBytes,
        };
    }

    public void Dispose() => _client.Dispose();
}
