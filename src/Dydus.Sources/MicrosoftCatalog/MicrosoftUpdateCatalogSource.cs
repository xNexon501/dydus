using System.Collections.Concurrent;
using System.Globalization;
using Dydus.Core;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>What the catalog has for one device.</summary>
/// <param name="Error">
/// Set when part of the lookup failed; <see cref="SourceBusyException"/> when the catalog asked to slow down, so the
/// device has to be asked about again. The candidates are then those of the answers that did come.
/// </param>
public sealed record CatalogLookup(IReadOnlyList<DriverCandidate> Candidates, SourceException? Error);

/// <summary>
/// Microsoft Update Catalog, a supplement to Windows Update with many more driver versions. The catalog's search page
/// finds the updates for a hardware ID; Microsoft's update sync service then describes them (hardware IDs, architecture,
/// driver date), up to 50 in one request. When that service doesn't answer, the catalog's own details pages do, one
/// per update and only for the most promising ones. Read-only: nothing is installed or written here. A wired Realtek
/// adapter is the only device a package is opened for, in memory (<see cref="PackageInside"/>).
/// </summary>
public sealed class MicrosoftUpdateCatalogSource : IDriverSource, IDisposable
{
    public const string SourceName = "Microsoft Update Catalog";

    /// <summary>The catalog shows this many rows per page.</summary>
    internal const int RowsPerPage = 25;

    /// <summary>
    /// Updates of one device described first. WHY not all at once: they are asked for in the order in which they would
    /// win, so the first ones nearly always settle it; the rest is read only when none of them fits the device. Accepted
    /// limit: an ID with a revision (<c>&amp;REV_</c>) is found through the one without it, so a later row can match more
    /// exactly than the first ones.
    /// </summary>
    internal const int FirstDescriptions = 5;

    /// <summary>Details pages read per device when the sync service doesn't answer. Each is a request of its own.</summary>
    internal const int MaxDetailsPages = 3;

    /// <summary>
    /// Hosts driver packages may come from. Only the one seen live (2026-11-29); another host is added only after seeing
    /// it in a real answer.
    /// </summary>
    public static readonly IReadOnlySet<string> DownloadHosts =
        new HashSet<string>(["catalog.s.download.windowsupdate.com"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Devices searched for at the same time. WHY not all: they are done in the order they come in, the most valuable ones first,
    /// and when the catalog gets too busy halfway, those are complete. WHY this many: twice the catalog's
    /// <see cref="CatalogClient.MaxConcurrentRequests"/>, so that there is always a search waiting to be sent. With 24, and with all
    /// at once, a first check took as long (measured 2026-12-28).
    /// </summary>
    internal const int DevicesAtOnce = 12;

    private readonly CatalogClient _client;
    private readonly SyncServiceClient _service;
    private readonly PackageInside _packages;
    private readonly Action<string>? _log;
    private readonly ResponseCache? _cache;
    private readonly DateOnly _today;

    // Within one run, each unique query and update is fetched once even when many devices share it. WHY Lazy: two devices can ask
    // at the same moment, and GetOrAdd alone would then send both requests.
    private readonly ConcurrentDictionary<string, Lazy<Task<SearchAnswer>>> _searches = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, Lazy<Task<CatalogUpdateDetails?>>> _details = new();
    private readonly ConcurrentDictionary<Guid, DriverMetadata> _descriptions = new();

    // Updates the sync service answered for, but has no description of. WHY kept: it takes eight requests to find that out, and
    // twenty devices of one chipset can share such an update.
    private readonly ConcurrentDictionary<Guid, byte> _undescribed = new();
    private readonly ConcurrentDictionary<string, byte> _unreadable = new(StringComparer.Ordinal);

    // The updates to describe next, by whichever devices, and their request; the one before it is still on its way.
    private readonly Lock _batchLock = new();
    private HashSet<Guid> _batchIds = [];
    private Task<SourceException?>? _batch;
    private Task _batchBefore = Task.CompletedTask;

    /// <param name="pace">What is known about the catalog being busy (<see cref="CatalogPace.Shared"/>); in memory when null.</param>
    /// <param name="log">Receives one line per request and per busy page (for --verbose).</param>
    /// <param name="waitWhileBlocked">
    /// Null (a check): while the catalog answers nobody, a request throws <see cref="SourceBusyException"/> at once. Set (an
    /// install the user started): called with how long to wait, then the request is sent.
    /// </param>
    public MicrosoftUpdateCatalogSource(
        ResponseCache? cache = null,
        CatalogPace? pace = null,
        Action<string>? log = null,
        Func<TimeSpan, CancellationToken, Task>? waitWhileBlocked = null)
        : this(new CatalogClient(cache: cache, pace: pace, log: log, waitWhileBlocked: waitWhileBlocked), new SyncServiceClient(log: log), cache, packages: new PackageInside(log: log), log: log)
    {
    }

    /// <param name="today">For tests; the current date when null.</param>
    internal MicrosoftUpdateCatalogSource(
        CatalogClient client, SyncServiceClient service, ResponseCache? cache = null, DateOnly? today = null, PackageInside? packages = null, Action<string>? log = null)
    {
        _packages = packages ?? new PackageInside();
        _log = log;
        _client = client;
        _service = service;
        _cache = cache;
        _today = today ?? DateOnly.FromDateTime(DateTime.UtcNow);
    }

    public string Name => SourceName;

    /// <summary>Whether the catalog has answered a request of this instance, so there is a connection. Answers from the cache don't count.</summary>
    public bool Answered => _client.Answered;

    /// <summary>The devices with something to search for, the most valuable ones first (see <see cref="CatalogQueries.Order"/>).</summary>
    public static IReadOnlyList<Device> LookupOrder(IEnumerable<Device> devices) => CatalogQueries.Order(devices);

    public async Task<IReadOnlyList<DriverCandidate>> FindCandidatesAsync(Device device, TargetPlatform platform, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        var found = (await FindAsync([device], platform, leaveOut: null, searched: null, cancellationToken).ConfigureAwait(false))[device];
        return found.Error is { } error && found.Candidates.Count == 0 ? throw error : found.Candidates;
    }

    /// <summary>
    /// Looks up all <paramref name="devices"/> together, the first ones first. WHY together: their searches run side by side, and one
    /// request describes the updates of many devices. One device's failure is in its own result and stops nothing.
    /// </summary>
    /// <param name="leaveOut">
    /// Drivers the caller will not offer (Windows refused them before). They are in the result, but the search for one that
    /// fits goes on past them.
    /// </param>
    /// <param name="searched">Called after each device's searches are done, on any thread.</param>
    public async Task<IReadOnlyDictionary<Device, CatalogLookup>> FindAsync(
        IReadOnlyCollection<Device> devices,
        TargetPlatform platform,
        Func<Device, DriverCandidate, bool>? leaveOut,
        Action<Device>? searched,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(platform);
        Lookup[] lookups = [.. devices.Distinct().Select(d => new Lookup(d, leaveOut))];
        var described = new ConcurrentBag<Task>();
        var options = new ParallelOptions { MaxDegreeOfParallelism = DevicesAtOnce, CancellationToken = cancellationToken };
        try
        {
            await Parallel.ForEachAsync(lookups, options, async (lookup, _) =>
            {
                await GuardAsync(lookup, () => SearchAllAsync(lookup, platform, cancellationToken), cancellationToken).ConfigureAwait(false);
                searched?.Invoke(lookup.Device);

                // WHY not waited for here: the place is for the next device's searches.
                described.Add(GuardAsync(lookup, () => DescribeAllAsync(lookup, platform, cancellationToken), cancellationToken));
            }).ConfigureAwait(false);
        }
        finally
        {
            // WHY also after a cancel: nothing may still be running when the caller closes the connections.
            await Task.WhenAll(described).ConfigureAwait(false);
        }

        return lookups.ToDictionary(l => l.Device, l => new CatalogLookup(l.Candidates, l.Error));
    }

    private async Task GuardAsync(Lookup lookup, Func<Task> work, CancellationToken cancellationToken)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // WHY everything: an answer for one device that nobody thought of must not take the other hundred along.
            _log?.Invoke($"{SourceName}: unexpected error for {lookup.Device.DisplayName}: {ex}");
            lookup.Error = ex as SourceException ?? new SourceException($"The look-up ended with an error of its own: {ex.Message}", ex);
        }
    }

    /// <summary>From the rows of a device's searches to the drivers they stand for.</summary>
    private async Task DescribeAllAsync(Lookup lookup, TargetPlatform platform, CancellationToken ct)
    {
        SourceException? serviceError = null;
        foreach (var part in (List<Row>[])[[.. lookup.Promising.Take(FirstDescriptions)], [.. lookup.Promising.Skip(FirstDescriptions)]])
        {
            if (part.Count > 0 && !lookup.HasUpdate(platform))
            {
                serviceError = await DescribeAsync(part, ct).ConfigureAwait(false) ?? serviceError;
                lookup.Candidates.AddRange(part.SelectMany(r => Described(r, platform)));
            }
        }

        // What the sync service could not describe: the catalog's own pages, for the updates most likely to win.
        await ReadDetailsPagesAsync(lookup, platform, serviceError, ct).ConfigureAwait(false);
        if (lookup.ForTheChip.Count > 0)
        {
            await LookInsideAsync(lookup, platform, ct).ConfigureAwait(false);
        }

        if (lookup.Skipped is not null && !lookup.HasUpdate(platform))
        {
            // WHY said: "nothing found" would be a claim about an ID nobody could ask about.
            lookup.Error ??= lookup.Skipped;
        }
    }

    /// <param name="Error">Set when only a part of the rows could be had.</param>
    /// <param name="Cut">There may be matches the catalog left out (<see cref="CatalogSearchPage.IsCut"/>).</param>
    private sealed record SearchAnswer(IReadOnlyList<CatalogSearchRow> Rows, SourceException? Error, bool Cut = false);

    /// <summary>A search row that fits this Windows and names a version.</summary>
    /// <param name="Query">Position of the ID that found it among the device's searched IDs. Lower is more specific.</param>
    private sealed record Row(CatalogSearchRow Data, int? MinBuild, DriverVersion Version, int Query)
    {
        public Guid Id => Data.UpdateId;
    }

    private sealed class Lookup(Device device, Func<Device, DriverCandidate, bool>? leaveOut)
    {
        public Device Device { get; } = device;

        /// <summary>The rows that could be an update, in the order in which they would win.</summary>
        public List<Row> Promising { get; set; } = [];

        public List<DriverCandidate> Candidates { get; } = [];

        /// <summary>For a wired Realtek adapter: the rows for its chip, whatever board they are described for.</summary>
        public IReadOnlyList<Row> ForTheChip { get; set; } = [];

        public SourceException? Error { get; set; }

        /// <summary>A search of this device is left out for now (see <see cref="CatalogPace.IsSkipped"/>).</summary>
        public SourceException? Skipped { get; set; }

        public bool HasUpdate(TargetPlatform platform) => Best(platform) is not null;

        public DriverCandidate? Best(TargetPlatform platform) =>
            DriverRanker.Check(Device, platform, Candidates.Where(c => leaveOut?.Invoke(Device, c) != true)).Best?.Candidate;
    }

    private async Task SearchAllAsync(Lookup lookup, TargetPlatform platform, CancellationToken ct)
    {
        var device = lookup.Device;
        var ids = CatalogQueries.IdsFor(device);
        var forTheChip = ForTheChipAsync(device, platform, ct);
        var search = Task.WhenAll(ids.Select(async id =>
        {
            try
            {
                return await SearchIdAsync(id, platform, ct).ConfigureAwait(false);
            }
            catch (SourceException ex)
            {
                return new SearchAnswer([], ex);
            }
        }));

        // WHY both here: after a cancel, a search left behind would still be running when the caller closes the connections.
        await Task.WhenAll(search, forTheChip).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var pages = await search.ConfigureAwait(false);

        // WHY busy first: it means "ask again later", while another failure would be shown as the device's result.
        // WHY a search that is left out for now is no error yet: the device's other searches may bring an update.
        var errors = pages.Select(p => p.Error).OfType<SourceException>().ToList();
        lookup.Error = errors.Where(e => e is not CatalogRequestSkippedException).OrderBy(e => e is not SourceBusyException).FirstOrDefault();
        lookup.Skipped = errors.OfType<CatalogRequestSkippedException>().FirstOrDefault();
        var rows = Fitting(pages.SelectMany((p, i) => p.Rows.Select(r => (Row: r, Query: i))), platform);
        var installed = DriverVersion.ParseOrNull(device.Driver?.Version);

        // WHY only these: every description costs time, and a version that isn't newer can win only over Windows' general driver.
        lookup.Promising = [.. rows.Where(r => device.Driver is null || (installed is { } iv && r.Version > iv) || DriverRanker.MayReplaceGeneric(device, ids[r.Query]))];
        if (lookup.Promising.Count == 0 && NotNewerFromSearch(rows, ids, device, platform) is { } notNewer)
        {
            lookup.Candidates.Add(notNewer);
        }

        lookup.ForTheChip = await forTheChip.ConfigureAwait(false);
    }

    /// <summary>
    /// The rows for the chip of a wired Realtek adapter that may be worth a look inside (<see cref="RealtekLan.WorthOpening"/>).
    /// Empty for any other device. A failure is only logged: the searches for the device's own IDs say what the check knows.
    /// </summary>
    private async Task<IReadOnlyList<Row>> ForTheChipAsync(Device device, TargetPlatform platform, CancellationToken ct)
    {
        if (!RealtekLan.IsWired(device) || RealtekLan.ChipId(device) is not { } chip)
        {
            return [];
        }

        IReadOnlyList<DriverVersion> Worth(List<Row> rows) => RealtekLan.WorthOpening(device, rows.Select(r => r.Version), _today);
        try
        {
            // WHY this search first for the older line: in the one for the newest Windows release the other line fills the page.
            // It is published for Windows 10 too, the other one never is.
            if (RealtekLan.InstalledLine(device.Driver?.Version) is { Family: RealtekLanFamily.Ndis } && platform.Build >= CatalogProducts.VibraniumBuild)
            {
                var older = Fitting((await SearchAsync($"{chip} {CatalogProducts.Vibranium}", ct).ConfigureAwait(false)).Rows.Select(r => (r, 0)), platform);
                if (Worth(older).Count > 0 || !RealtekLan.MayChangeLine(device, _today))
                {
                    return older;
                }
            }

            return Fitting((await SearchIdAsync(chip, platform, ct).ConfigureAwait(false)).Rows.Select(r => (r, 0)), platform);
        }
        catch (SourceException ex)
        {
            _log?.Invoke($"The other drivers for {chip} were not looked at: {ex.Message}");
            return [];
        }
    }

    /// <summary>
    /// Opens the newest packages for the chip of a wired Realtek adapter, until one fits the device. WHY one per version: all of
    /// Realtek's updates with the same version hold the same INF (13 packages compared, 2026-12-24).
    /// </summary>
    private async Task LookInsideAsync(Lookup lookup, TargetPlatform platform, CancellationToken ct)
    {
        var best = lookup.Best(platform)?.Version;
        foreach (var version in RealtekLan.WorthOpening(lookup.Device, lookup.ForTheChip.Select(r => r.Version), _today))
        {
            if (best is { } offered && version <= offered)
            {
                return;
            }

            var rows = lookup.ForTheChip.Where(r => r.Version == version && r.Data.SizeBytes is not > PackageInside.MaxPackageBytes).ToList();
            await DescribeAsync(rows, ct).ConfigureAwait(false);

            // WHY by the description: the same version is there for ARM64 too, and the search does not show which one a row is.
            if (rows.Find(r => _descriptions.TryGetValue(r.Id, out var d) && d.Drivers.Any(x => x.Ids.ContainsKey(platform.Architecture))) is not { } row)
            {
                continue;
            }

            try
            {
                var inside = await InsideAsync(row, lookup.Device, platform, ct).ConfigureAwait(false);
                lookup.Candidates.AddRange(inside.For(platform).Where(d => d.HardwareIds.Count > 0).Select(d => ToCandidate(d, row)).OfType<DriverCandidate>());
            }
            catch (SourceException ex)
            {
                _log?.Invoke($"No look inside {row.Data.Title}: {ex.Message}");
                continue;
            }

            if (lookup.Best(platform) is { } found && Guid.Parse(found.Id) == row.Id)
            {
                return;
            }
        }
    }

    private async Task<DriverMetadata> InsideAsync(Row row, Device device, TargetPlatform platform, CancellationToken ct)
    {
        // WHY the board in the key: only this device's IDs are kept.
        string key = $"{CacheKey(row.Id)}/inside/{device.HardwareIds[0]}";
        if (_cache is not null && _cache.TryGet(key, out string json) && DriverMetadata.FromJson(json, row.Id) is { } saved)
        {
            return saved;
        }

        var download = await GetDownloadAsync(row.Id, ct).ConfigureAwait(false);
        var inside = await _packages.ReadAsync(row.Id, row.Data.Title, download, device, platform, ct).ConfigureAwait(false);
        _cache?.Set(key, inside.ToJson());
        return inside;
    }

    /// <summary>
    /// Rows for this Windows build with a known version, each update once, in the order in which they would win: the more
    /// specific ID, then the higher version. Extensions are left out, they are never a device's driver.
    /// </summary>
    /// <param name="forThisWindows">
    /// Somebody else already said that these drivers are for this Windows, so a product whose name can't be read counts as fitting.
    /// </param>
    private List<Row> Fitting(IEnumerable<(CatalogSearchRow Row, int Query)> rows, TargetPlatform platform, bool forThisWindows = false) =>
    [
        .. rows
            .DistinctBy(r => r.Row.UpdateId)
            .Where(r => !UpdateTitle.IsExtension(r.Row.Title) && (forThisWindows || IsKnownProduct(r.Row.Products)))
            .Select(r => (r.Row, r.Query, MinBuild: MinBuildOf(r.Row.Products, platform, forThisWindows), Version: VersionOf(r.Row.Version, r.Row.Title)))
            .Where(r => r.MinBuild is { } build && build <= platform.Build && r.Version is not null)
            .Select(r => new Row(r.Row, r.MinBuild, r.Version!.Value, r.Query))
            .OrderBy(r => r.Query)
            .ThenByDescending(r => r.Version)
            .ThenByDescending(r => r.Data.LastUpdated)
            .ThenBy(r => r.Id),
    ];

    /// <summary>
    /// WHY this Windows' own build for a name that can't be read: without a build the ranker takes no driver. WHY not for every name:
    /// the same driver can be listed a second time for a newer Windows only, and that one is not for this PC.
    /// </summary>
    private static int? MinBuildOf(string products, TargetPlatform platform, bool forThisWindows) =>
        CatalogProducts.MinBuild(products, platform) ?? (forThisWindows && CatalogProducts.IsUnreadable(products) ? platform.Build : null);

    /// <summary>
    /// False for a client Windows named in a way this version can't read. WHY logged: the day Microsoft names its products
    /// differently, the log of a user has to say so, or it looks as if there were no drivers.
    /// </summary>
    private bool IsKnownProduct(string products)
    {
        if (!CatalogProducts.IsUnreadable(products))
        {
            return true;
        }

        if (_unreadable.TryAdd(products, 0))
        {
            _log?.Invoke($"Drivers for \"{products}\" are left out: {ProductInfo.Name} can't tell which Windows that is.");
        }

        return false;
    }

    /// <summary>
    /// For a device with a driver when no search row is newer: the newest row for this Windows as a candidate made
    /// from the search alone, so the ranker reports the device as up to date instead of "nothing found". It names the
    /// searched ID as its hardware ID and this PC's architecture, which the update's description would have confirmed.
    /// WHY without the description: most devices are up to date, and it would only tell "up to date" from "not found".
    /// Such a candidate can never become an offer: its version is not newer than the installed driver, and it names no
    /// provider, without which the ranker never puts it in the place of Windows' general driver. Accepted limits: the search also finds IDs that start with the asked one, so a device the
    /// catalog has nothing for can show as up to date instead of "no update offered" (neither offers anything). Its
    /// date is the row's "last updated" date in the catalog, not the driver date.
    /// </summary>
    private static DriverCandidate? NotNewerFromSearch(List<Row> rows, IReadOnlyList<string> ids, Device device, TargetPlatform platform)
    {
        if (device.Driver is null || rows.MaxBy(r => r.Version) is not { } newest)
        {
            return null;
        }

        return new DriverCandidate
        {
            Source = SourceName,
            Id = newest.Id.ToString("D", CultureInfo.InvariantCulture),
            Title = newest.Data.Title,
            Version = newest.Version,
            Date = newest.Data.LastUpdated ?? DateOnly.MinValue,
            Architectures = [platform.Architecture],
            MinOsBuild = newest.MinBuild,
            HardwareIds = [ids[newest.Query]],
            SizeBytes = newest.Data.SizeBytes,
        };
    }

    /// <summary>
    /// The newest rows for a device ID. WHY more than one search for a common device: the catalog looks at 1000 matches at
    /// most and sorts only those (<see cref="CatalogSearchPage.IsCut"/>), so its first page need not hold the newest driver.
    /// What was published for one Windows release does: tried on 20 common devices (2026-12-24), the newest release with a
    /// full page always had the newest version that any of seven searches found. WHY one after the other and no more than
    /// needed: the catalog answers about 200 searches in a few minutes, and one PC needs more than 100 without any of these.
    /// </summary>
    private async Task<SearchAnswer> SearchIdAsync(string id, TargetPlatform platform, CancellationToken ct)
    {
        var all = await PageAsync(id, byVersion: false, ct).ConfigureAwait(false);
        if (!all.Cut)
        {
            return await SearchAsync(id, ct).ConfigureAwait(false);
        }

        async Task<SearchAnswer> NarrowAsync(string words)
        {
            string query = $"{id} {words}";
            try
            {
                // WHY by version at once when all dates are the same (Intel's chipset drivers): sorted by date, the page would
                // be a random one.
                return await (HasOneDate(all.Rows) ? PageAsync(query, byVersion: true, ct) : SearchAsync(query, ct)).ConfigureAwait(false);
            }
            catch (SourceException ex)
            {
                // WHY not thrown: the rows of the first search still count, but nothing newer among them means nothing.
                return new SearchAnswer([], ex);
            }
        }

        var answers = new List<SearchAnswer> { all };
        string? newer = await NewerReleaseAsync(platform, ct).ConfigureAwait(false);
        foreach (string release in CatalogProducts.ReleaseWords(platform, newer))
        {
            var published = await NarrowAsync(release).ConfigureAwait(false);
            answers.Add(published);

            // WHY on to an older release after a page that is not full: makers stop at the Windows of their time, so an older
            // device has few drivers for the newest one, or none, and its newest driver is published for an older one.
            if (published.Error is null && published.Rows.Count < RowsPerPage)
            {
                continue;
            }

            if (published.Cut)
            {
                // Still more than 1000: this year's. WHY the year before after a page that is not full: in January the newest
                // driver is most likely from December.
                var year = await NarrowAsync($"{release} {_today.Year}").ConfigureAwait(false);
                answers.Add(year);
                if (year.Error is null && year.Rows.Count < RowsPerPage)
                {
                    answers.Add(await NarrowAsync($"{release} {_today.Year - 1}").ConfigureAwait(false));
                }
            }

            // WHY on after a release this version doesn't know, also when its page is full: while a Windows is new, makers go on
            // publishing their newest driver for the one before it (Realtek on 26H1, 2026-12-25).
            if (release != newer)
            {
                break;
            }
        }

        return new SearchAnswer(
            [.. answers.SelectMany(a => a.Rows).DistinctBy(r => r.UpdateId)],
            answers.Select(a => a.Error).OfType<SourceException>().OrderBy(e => e is CatalogRequestSkippedException).FirstOrDefault());
    }

    /// <summary>
    /// The release of this Windows when it is newer than those DYDUŚ knows and somebody publishes drivers for it. WHY asked: a new
    /// Windows has no drivers of its own for months, and a word that finds nothing would cost every common device a search. One
    /// search answers it for all of them.
    /// </summary>
    private async Task<string?> NewerReleaseAsync(TargetPlatform platform, CancellationToken ct)
    {
        if (CatalogProducts.NewerRelease(platform) is not { } release)
        {
            return null;
        }

        try
        {
            var page = await PageAsync(CatalogProducts.DriversFor(release), byVersion: false, ct).ConfigureAwait(false);
            return page.Rows.Any(r => CatalogProducts.MinBuild(r.Products, platform) is not null) ? release : null;
        }
        catch (SourceException ex)
        {
            _log?.Invoke($"Not known whether there are drivers for {release} yet: {ex.Message}");
            return null;
        }
    }

    /// <summary>The rows of a search: the newest by date, and by version too when the page can't show all of the newest date.</summary>
    private async Task<SearchAnswer> SearchAsync(string query, CancellationToken ct)
    {
        var page = await PageAsync(query, byVersion: false, ct).ConfigureAwait(false);

        // WHY a second search: rows of the same date come in no fixed order. When the whole page has one date (all of
        // Intel's chipset packages say 1968-07-18), the newest version may be on a later page, and two checks in a
        // row could find different ones.
        if (page.Rows.Count < RowsPerPage || !HasOneDate(page.Rows))
        {
            return page;
        }

        try
        {
            var byVersion = await PageAsync(query, byVersion: true, ct).ConfigureAwait(false);
            return page with { Rows = [.. page.Rows.Concat(byVersion.Rows).DistinctBy(r => r.UpdateId)] };
        }
        catch (SourceException ex)
        {
            // WHY told: these rows are a random part of the newest date, so nothing newer among them means nothing.
            return page with { Error = ex };
        }
    }

    private static bool HasOneDate(IReadOnlyList<CatalogSearchRow> rows) => rows.All(r => r.LastUpdated == rows[0].LastUpdated);

    /// <summary>The first page of a search, newest date or highest version first. Asked for once per run.</summary>
    private Task<SearchAnswer> PageAsync(string query, bool byVersion, CancellationToken ct)
    {
        return _searches.GetOrAdd(SearchUrl(query, byVersion), url => new Lazy<Task<SearchAnswer>>(() => ReadAsync(url))).Value;

        async Task<SearchAnswer> ReadAsync(string url)
        {
            var page = await _client.GetAsync(url, CatalogParser.ParseSearchPage, ct).ConfigureAwait(false);
            return new SearchAnswer(page.Rows, null, page.IsCut);
        }
    }

    /// <summary>The catalog's page with the results for <paramref name="text"/>, newest first, for the user's browser.</summary>
    public static Uri SearchPage(string text) => new(CatalogClient.BaseUri, SearchUrl(text, byVersion: false));

    internal static string SearchUrl(string query, bool byVersion = false) =>
        $"Search.aspx?q={Uri.EscapeDataString(query)}&scol={(byVersion ? "DriverVerVersion" : "DateComputed")}&sdir=desc";

    /// <summary>Gets the descriptions of the rows' updates that are not known yet, from the cache or the sync service.</summary>
    /// <returns>Set when the sync service did not answer for all of them.</returns>
    private async Task<SourceException?> DescribeAsync(IEnumerable<Row> rows, CancellationToken ct)
    {
        var wanted = new List<Guid>();
        foreach (var id in rows.Select(r => r.Id).Distinct().Where(id => !IsSettled(id)))
        {
            if (_cache is not null && _cache.TryGet(CacheKey(id), out string json) && DriverMetadata.FromJson(json, id) is { } saved)
            {
                _descriptions[id] = saved;
            }
            else
            {
                wanted.Add(id);
            }
        }

        return wanted.Count == 0 ? null : await AskTogetherAsync(wanted, ct).ConfigureAwait(false);
    }

    /// <summary>The sync service has said what there is to say about this update.</summary>
    private bool IsSettled(Guid id) => _descriptions.ContainsKey(id) || _undescribed.ContainsKey(id);

    /// <summary>
    /// Asks the sync service, one request after the other; what is wanted while one is on its way goes out with the next. WHY: the
    /// devices come here one by one, and a request for each would be a hundred small ones.
    /// </summary>
    private Task<SourceException?> AskTogetherAsync(List<Guid> wanted, CancellationToken ct)
    {
        lock (_batchLock)
        {
            _batchIds.UnionWith(wanted);
            if (_batch is null)
            {
                _batchBefore = _batch = AskNextAsync(_batchBefore, ct);
            }

            return _batch;
        }
    }

    private async Task<SourceException?> AskNextAsync(Task before, CancellationToken ct)
    {
        // WHY ForceYielding: the caller holds the lock. WHY without the errors of the one before: they belong to those who wait for it.
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ForceYielding);
        List<Guid> ids;
        lock (_batchLock)
        {
            ids = [.. _batchIds.Where(id => !IsSettled(id))];
            _batchIds = [];
            _batch = null;
        }

        var (updates, error) = await _service.GetAsync(ids, ct).ConfigureAwait(false);
        foreach (var update in updates)
        {
            _descriptions[update.Metadata.UpdateId] = update.Metadata;
            _cache?.Set(CacheKey(update.Metadata.UpdateId), update.Metadata.ToJson());
        }

        if (error is null)
        {
            // WHY only without an error: after one, it is not known which updates were not answered for.
            ids.Where(id => !_descriptions.ContainsKey(id)).ToList().ForEach(id => _undescribed.TryAdd(id, 0));
        }

        return error;
    }

    private static string CacheKey(Guid updateId) => $"https://{SyncServiceClient.Host}/driver/{updateId:D}";

    private IEnumerable<DriverCandidate> Described(Row row, TargetPlatform platform) =>
        _descriptions.TryGetValue(row.Id, out var description)
            ? description.For(platform).Select(d => ToCandidate(d, row)).OfType<DriverCandidate>()
            : [];

    /// <summary>
    /// The catalog's details pages for updates the sync service did not describe, at most <see cref="MaxDetailsPages"/>, in
    /// the order in which they would win, until the best driver found so far is reached.
    /// </summary>
    private async Task ReadDetailsPagesAsync(Lookup lookup, TargetPlatform platform, SourceException? serviceError, CancellationToken ct)
    {
        // WHY also when there is an update already: it may be an older one, only because the newest has no description.
        // WHY up to the best one: the rows after it could not win.
        int read = 0;
        foreach (var row in lookup.Promising)
        {
            if (!_descriptions.ContainsKey(row.Id))
            {
                if (read == MaxDetailsPages)
                {
                    if (!lookup.HasUpdate(platform))
                    {
                        lookup.Error ??= serviceError ?? new SourceException("Microsoft did not describe all drivers it lists for this device.");
                    }

                    return;
                }

                read++;
                try
                {
                    if (await DetailsAsync(row.Id, ct).ConfigureAwait(false) is { } details && ToCandidate(details, row) is { } candidate)
                    {
                        lookup.Candidates.Add(candidate);
                    }
                }
                catch (SourceException ex)
                {
                    lookup.Error ??= ex;
                    return;
                }
            }

            if (lookup.Best(platform) is { } best && Guid.Parse(best.Id) == row.Id)
            {
                return;
            }
        }
    }

    private Task<CatalogUpdateDetails?> DetailsAsync(Guid updateId, CancellationToken ct) =>
        _details.GetOrAdd(updateId, id => new Lazy<Task<CatalogUpdateDetails?>>(() => DetailsOrSkipAsync(id, ct))).Value;

    /// <summary>Null when the catalog no longer serves the update: that row is just left out.</summary>
    private async Task<CatalogUpdateDetails?> DetailsOrSkipAsync(Guid updateId, CancellationToken ct)
    {
        try
        {
            return await _client.GetAsync(
                $"ScopedViewInline.aspx?updateid={updateId.ToString("D", CultureInfo.InvariantCulture)}",
                html => CatalogParser.ParseDetails(html, updateId),
                ct).ConfigureAwait(false);
        }
        catch (CatalogRequestSkippedException)
        {
            return null;
        }
    }

    /// <summary>
    /// The catalog update that carries exactly this driver for this device ID, for this platform. WHY: Windows Update
    /// offers drivers without a download address, so its offers are installed through the same package from the catalog.
    /// Null when the catalog has no such package. WHY the version in the search: the catalog finds updates that match every
    /// word, so an older version is found too, which the newest 25 of the ID alone would not show.
    /// </summary>
    /// <exception cref="SourceException">The catalog could not be asked, or this search is left out for now: that says nothing
    /// about whether it has the package.</exception>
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

        bool Fits(DriverCandidate c) =>
            c.Version == version
            && c.HardwareIds.Contains(hardwareId, StringComparer.OrdinalIgnoreCase)
            && (c.Architectures.Count == 0 || c.Architectures.Contains(platform.Architecture, StringComparer.OrdinalIgnoreCase));

        var found = await SearchAsync($"{hardwareId} {version}", cancellationToken).ConfigureAwait(false);

        // WHY for this Windows: Windows Update offers only what is for the PC it runs on. Without that, a driver for a Windows this
        // version can't name would be reported as missing in the catalog.
        var rows = Fitting(found.Rows.Select(r => (r, 0)), platform, forThisWindows: true).Where(r => r.Version == version).ToList();
        var error = await DescribeAsync(rows, cancellationToken).ConfigureAwait(false);
        if (rows.SelectMany(r => Described(r, platform)).FirstOrDefault(Fits) is { } described)
        {
            return described;
        }

        foreach (var row in rows.Where(r => !_descriptions.ContainsKey(r.Id)).Take(MaxDetailsPages))
        {
            if (await DetailsAsync(row.Id, cancellationToken).ConfigureAwait(false) is { } details && ToCandidate(details, row) is { } candidate && Fits(candidate))
            {
                return candidate;
            }
        }

        // WHY not null then: the caller takes null for "the catalog doesn't have it".
        return (found.Error ?? (rows.Count(r => !_descriptions.ContainsKey(r.Id)) > MaxDetailsPages ? error : null)) is { } incomplete
            ? throw incomplete
            : null;
    }

    /// <summary>
    /// The package file of a catalog update (<see cref="DriverCandidate.Id"/>), with its hashes: from the sync service, or
    /// from the catalog's download dialog when that doesn't answer. Always asked live, never taken from a cache: this
    /// decides what gets installed. WHY exactly one file: driver updates in the catalog are a single CAB, and an update
    /// with more files is not something the installer knows how to handle.
    /// </summary>
    /// <exception cref="SourceException">Neither describes exactly one allowed file.</exception>
    public async Task<PackageDownload> GetDownloadAsync(Guid updateId, CancellationToken cancellationToken)
    {
        var (updates, _) = await _service.GetAsync([updateId], cancellationToken).ConfigureAwait(false);
        if (updates.FirstOrDefault(u => u.Metadata.UpdateId == updateId) is { } update)
        {
            return SyncServiceParser.ToDownload(update);
        }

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
    /// The version field, or the version at the end of the title when the field says "n/a". WHY: older catalog
    /// entries have no version field ("Realtek - Net - 1168.10.720.2022"), and skipping them could hide an
    /// update. The real version is read again from the package INF before anything is installed.
    /// </summary>
    internal static DriverVersion? VersionOf(string field, string title) =>
        DriverVersion.ParseOrNull(field) ?? UpdateTitle.Version(title);

    private static DriverCandidate? ToCandidate(CatalogUpdateDetails details, Row row)
    {
        if ((VersionOf(details.Version, details.Title) ?? UpdateTitle.Version(row.Data.Title)) is not { } version)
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
            MinOsBuild = row.MinBuild,
            HardwareIds = details.HardwareIds,
            SizeBytes = row.Data.SizeBytes,
        };
    }

    public void Dispose()
    {
        _client.Dispose();
        _service.Dispose();
        _packages.Dispose();
    }
}
