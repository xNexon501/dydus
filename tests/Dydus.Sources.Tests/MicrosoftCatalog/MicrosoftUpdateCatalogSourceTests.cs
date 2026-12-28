using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public sealed partial class MicrosoftUpdateCatalogSourceTests : IDisposable
{
    private const string Win11 = "Windows 11 Client, version 24H2 and later, Servicing Drivers";
    private const string Subsys = @"PCI\VEN_1234&DEV_0001&SUBSYS_00010001";
    private const string General = @"PCI\VEN_1234&DEV_0001";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"));
    private readonly FakeSyncService _service = new();
    private readonly Dictionary<string, List<(Guid Id, string Title, string Products, string Date, string Version)>> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _totals = new(StringComparer.OrdinalIgnoreCase);
    private readonly FakeHandler _catalog;

    public MicrosoftUpdateCatalogSourceTests()
    {
        _catalog = new FakeHandler(uri => uri.AbsolutePath == "/Search.aspx" ? FakeHandler.Html(Page(Query(uri))) : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public void Dispose()
    {
        _service.Dispose();
        _catalog.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private MicrosoftUpdateCatalogSource Source(HttpMessageHandler? catalog = null, ResponseCache? cache = null, CatalogPace? pace = null) =>
        new(new CatalogClient(() => catalog ?? _catalog, cache, TimeSpan.Zero, pace), new SyncServiceClient(_service), cache, today: new DateOnly(2026, 12, 24));

    /// <summary>"PCI\X" for a search by date, "PCI\X|version" for one by version.</summary>
    private static string Query(Uri uri)
    {
        var match = QueryPattern().Match(uri.Query);
        return Uri.UnescapeDataString(match.Groups["q"].Value) + (match.Groups["sort"].Value == "DriverVerVersion" ? "|version" : "");
    }

    private IEnumerable<string> Searches => _catalog.Requests.Where(u => u.AbsolutePath == "/Search.aspx").Select(Query);

    private string Page(string query)
    {
        if (!_pages.TryGetValue(query, out var rows))
        {
            return Fixtures.SearchNoResults;
        }

        var html = new StringBuilder().Append(CultureInfo.InvariantCulture, $"<span id=\"ctl00_catalogBody_searchDuration\">1 - {rows.Count} of {_totals.GetValueOrDefault(query, rows.Count)} (page 1 of 1)</span>")
            .Append("<table id=\"ctl00_catalogBody_updateMatches\">");
        foreach (var (row, i) in rows.Select((r, i) => (r, i)))
        {
            string[] cells = [row.Title, row.Products, "Drivers (Other Hardware)", row.Date, row.Version, "1.0 MB <span id=\"" + row.Id + "_originalSize\">1048576</span>"];
            for (int c = 0; c < cells.Length; c++)
            {
                html.Append(CultureInfo.InvariantCulture, $"<td id=\"{row.Id}_C{c + 1}_R{i}\">{cells[c]}</td>");
            }
        }

        return html.Append("</table>").ToString();
    }

    /// <summary>A driver in the search for <paramref name="query"/> and, with these IDs, in the sync service.</summary>
    private Guid Driver(string query, string version, string[] ids, string date = "2026-01-01", string? title = null, string products = Win11, string system = "amd64.10.0", bool described = true)
    {
        title ??= $"Maker System Driver Update ({version})";
        var id = described ? _service.Add(title, version, date, ids, system) : Guid.NewGuid();
        Row(query, id, title, version, date, products);
        return id;
    }

    private void Row(string query, Guid id, string title, string version, string date = "2026-01-01", string products = Win11)
    {
        if (!_pages.TryGetValue(query, out var rows))
        {
            _pages[query] = rows = [];
        }

        rows.Add((id, title, products, DateOnly.Parse(date, CultureInfo.InvariantCulture).ToString("M/d/yyyy", CultureInfo.InvariantCulture), version));
    }

    private static Device Dev(string? version = "1.0", string match = General, string instance = "1") => new()
    {
        InstanceId = instance,
        FriendlyName = "Device " + instance,
        HardwareIds = [Subsys, General],
        Driver = version is null ? null : new InstalledDriver { Version = version, Date = new DateOnly(2020, 1, 1), InfPath = "oem1.inf", MatchingDeviceId = match },
    };

    private static DriverOffer? Best(Device device, IEnumerable<DriverCandidate> candidates, TargetPlatform? platform = null) => DriverRanker.Check(device, platform ?? _win11, candidates).Best;

    [Fact]
    public async Task EveryIdOfTheDeviceIsSearched_NotOnlyTheFirstWithResults()
    {
        // The maker's newest driver is only listed under the other ID.
        Driver(General, "2.0", [General]);
        var newest = Driver(Subsys, "3.0", [Subsys]);
        using var source = Source();
        var device = Dev();

        var found = await source.FindCandidatesAsync(device, _win11, Ct);

        Assert.Equal([General, Subsys], Searches.Order());
        Assert.Equal(newest.ToString(), Best(device, found)?.Candidate.Id);
    }

    /// <summary>Devices with one ID each, and a newer driver for every one of them.</summary>
    private List<Device> WithUpdates(int count)
    {
        var devices = Enumerable.Range(0, count).Select(i => new Device
        {
            InstanceId = $"{i:00}",
            HardwareIds = [$@"USB\VID_1234&PID_00{i:00}"],
            Driver = new InstalledDriver { Version = "1.0", InfPath = "oem1.inf", MatchingDeviceId = $@"USB\VID_1234&PID_00{i:00}" },
        }).ToList();
        devices.ForEach(d => Driver(d.HardwareIds[0], "2.0", [.. d.HardwareIds]));
        return devices;
    }

    [Fact]
    public async Task ManyDevices_AreDescribedTogether_WhileTheOthersAreStillSearchedFor()
    {
        // The service answers only when all searches are done: the first request is on its way that long, all others wait for the next.
        var devices = WithUpdates(MicrosoftUpdateCatalogSource.DevicesAtOnce + 8);
        var searchesDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.Held = searchesDone.Task;
        using var source = Source();
        var searched = new List<Device>();

        var found = await source.FindAsync(
            devices,
            _win11,
            leaveOut: null,
            d =>
            {
                lock (searched)
                {
                    searched.Add(d);
                    if (searched.Count == devices.Count)
                    {
                        searchesDone.SetResult();
                    }
                }
            },
            Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);

        Assert.All(devices, d => Assert.NotNull(Best(d, found[d].Candidates)));
        Assert.InRange(_service.Asked.Count, 1, devices.Count / 4);
        Assert.Equal(devices.Count, _service.Asked.Sum(a => a.Ids.Count));
        Assert.Equal(1, _service.Logins);
        Assert.Equal(devices.Select(d => d.InstanceId), searched.Select(d => d.InstanceId).Order());
    }

    [Fact]
    public async Task FirstDevices_AreSearchedForFirst()
    {
        // Every device needs a second search. If all were started at once, that one would wait behind the first search of the last device.
        var devices = WithUpdates(3 * MicrosoftUpdateCatalogSource.DevicesAtOnce);
        devices.ForEach(d => _totals[d.HardwareIds[0]] = 1000);
        int searched = 0, mostAhead = 0;
        var arrival = new Lock();
        using var catalog = new FakeHandler(uri =>
        {
            lock (arrival)
            {
                mostAhead = Math.Max(mostAhead, devices.FindIndex(d => d.HardwareIds[0] == Query(uri)) - searched);
                return FakeHandler.Html(Page(Query(uri)));
            }
        });
        using var source = Source(catalog);

        await source.FindAsync(
            devices,
            _win11,
            leaveOut: null,
            _ =>
            {
                lock (arrival)
                {
                    searched++;
                }
            },
            Ct);

        Assert.Equal(devices.Count, searched);
        Assert.InRange(mostAhead, 0, MicrosoftUpdateCatalogSource.DevicesAtOnce - 1);
    }

    [Fact]
    public async Task UpdateSeveralDevicesShare_IsAskedForOnce()
    {
        var devices = WithUpdates(6);
        var shared = _service.Add("Shared", "3.0", "2026-02-02", [.. devices.Select(d => d.HardwareIds[0])]);
        devices.ForEach(d => Row(d.HardwareIds[0], shared, "Shared", "3.0"));
        using var source = Source();

        var found = await source.FindAsync(devices, _win11, leaveOut: null, searched: null, Ct);

        Assert.All(devices, d => Assert.Equal(shared.ToString(), Best(d, found[d].Candidates)?.Candidate.Id));
        Assert.Equal(1, _service.Asked.Sum(a => a.Ids.Count(id => id == shared)));
    }

    [Fact]
    public async Task UpdateTheServiceDoesNotKnow_IsNotAskedForAgainForTheNextDevice()
    {
        var devices = WithUpdates(2);
        var unknown = Guid.NewGuid();
        devices.ForEach(d => Row(d.HardwareIds[0], unknown, "Unknown", "3.0"));
        using var source = Source();

        await source.FindAsync([devices[0]], _win11, leaveOut: null, searched: null, Ct);
        int revisions = _service.Asked.Count(a => a.Ids.Contains(unknown));
        var found = await source.FindAsync([devices[1]], _win11, leaveOut: null, searched: null, Ct);

        Assert.NotEqual(0, revisions);
        Assert.Equal(revisions, _service.Asked.Count(a => a.Ids.Contains(unknown)));
        Assert.NotNull(Best(devices[1], found[devices[1]].Candidates));
    }

    [Fact]
    public async Task UpdateTheServiceFailedFor_IsAskedForAgainForTheNextDevice()
    {
        var devices = WithUpdates(2);
        var shared = _service.Add("Shared", "3.0", "2026-02-02", [.. devices.Select(d => d.HardwareIds[0])]);
        devices.ForEach(d => Row(d.HardwareIds[0], shared, "Shared", "3.0"));
        _service.Faults.Enqueue("Internal error");
        _service.Faults.Enqueue("Internal error");
        using var source = Source();

        await source.FindAsync([devices[0]], _win11, leaveOut: null, searched: null, Ct);
        Assert.Empty(_service.Asked);
        var found = await source.FindAsync([devices[1]], _win11, leaveOut: null, searched: null, Ct);

        Assert.Equal(shared.ToString(), Best(devices[1], found[devices[1]].Candidates)?.Candidate.Id);
    }

    [Fact]
    public async Task Cancelled_WhileDescriptionsAreOnTheirWay_EndsAtOnce()
    {
        var devices = WithUpdates(4);
        _service.Held = new TaskCompletionSource().Task;
        using var source = Source();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        int searched = 0;

        var check = source.FindAsync(
            devices,
            _win11,
            leaveOut: null,
            _ =>
            {
                if (Interlocked.Increment(ref searched) == devices.Count)
                {
                    cancel.Cancel();
                }
            },
            cancel.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(30), Ct));
    }

    [Fact]
    public async Task RowsPastTheFirstOnes_AreDescribedOnlyWhenNoneOfThoseFits()
    {
        // The newest ones are for ARM, need a newer driver date or belong to another device; the search can't tell.
        for (int i = 0; i < MicrosoftUpdateCatalogSource.FirstDescriptions; i++)
        {
            Driver(Subsys, $"9.{i}", [Subsys], system: "arm64.10.0");
        }

        var fits = Driver(Subsys, "2.0", [Subsys]);
        using var source = Source();
        var device = Dev(match: Subsys);

        var found = await source.FindCandidatesAsync(device, _win11, Ct);

        Assert.Equal(fits.ToString(), Best(device, found)?.Candidate.Id);
        Assert.Equal([MicrosoftUpdateCatalogSource.FirstDescriptions, 1], _service.Asked.Select(a => a.Ids.Count));

        // With a fitting one among the first, the rest is never asked for.
        Driver(Subsys, "9.9", [Subsys]);
        _service.Asked.Clear();
        using var again = Source();
        Assert.Equal(new DriverVersion(9, 9, 0, 0), Best(device, await again.FindCandidatesAsync(device, _win11, Ct))?.Candidate.Version);
        Assert.Equal(MicrosoftUpdateCatalogSource.FirstDescriptions, Assert.Single(_service.Asked).Ids.Count);
    }

    [Fact]
    public async Task DriverTheCallerLeavesOut_DoesNotEndTheSearch()
    {
        for (int i = 0; i < MicrosoftUpdateCatalogSource.FirstDescriptions; i++)
        {
            Driver(Subsys, "9.0", [Subsys]);
        }

        Driver(Subsys, "2.0", [Subsys]);
        using var source = Source();
        var device = Dev(match: Subsys);

        var found = await source.FindAsync([device], _win11, (_, c) => c.Version.ToString() == "9.0.0.0" || c.Version.ToString() == "9.0", searched: null, Ct);

        Assert.Contains(found[device].Candidates, c => c.Version == new DriverVersion(2, 0, 0, 0));
    }

    [Fact]
    public async Task Extension_IsNeverACandidate()
    {
        Driver(Subsys, "27.0.2.20", [Subsys], title: "Huawei Device Co., Ltd. - Extension - 27.0.2.20");
        Driver(Subsys, "27.0.2.21", [Subsys], title: "Maker Extension Driver Update (27.0.2.21)");
        var driver = Driver(Subsys, "2.0", [Subsys]);
        using var source = Source();

        var found = await source.FindCandidatesAsync(Dev(match: Subsys), _win11, Ct);

        Assert.Equal([driver.ToString()], found.Select(c => c.Id));
    }

    [Fact]
    public async Task PageFullOfOneDate_IsAlsoAskedByVersion()
    {
        for (int i = 0; i < MicrosoftUpdateCatalogSource.RowsPerPage; i++)
        {
            Driver(Subsys, "10.1.36.6", [Subsys], date: "1968-07-18");
        }

        var newest = Driver(Subsys + "|version", "10.1.36.7", [Subsys], date: "1968-07-18");
        using var source = Source();
        var device = Dev(match: Subsys) with { Driver = new InstalledDriver { Version = "10.1.1.1", Date = new DateOnly(1968, 7, 18), InfPath = "oem1.inf", MatchingDeviceId = Subsys } };

        var found = await source.FindCandidatesAsync(device, _win11, Ct);

        Assert.Equal([Subsys, Subsys + "|version"], Searches);
        Assert.Equal(newest.ToString(), Best(device, found)?.Candidate.Id);
    }

    [Fact]
    public async Task NothingNewer_IsUpToDateWithoutADescription()
    {
        Driver(Subsys, "1.0", [Subsys]);
        using var source = Source();
        var device = Dev(match: Subsys);

        var candidate = Assert.Single(await source.FindCandidatesAsync(device, _win11, Ct));

        Assert.Empty(_service.Asked);
        Assert.Equal([Subsys], candidate.HardwareIds);
        Assert.Equal(MicrosoftUpdateCatalogSource.SourceName, candidate.Source);
        Assert.Equal(26100, candidate.MinOsBuild);
        var check = DriverRanker.Check(device, _win11, [candidate]);
        Assert.Equal(UpdateStatus.UpToDate, check.Status);
        Assert.Null(check.Best);
    }

    /// <summary>Windows' general sound driver is 10.0, the maker's own is 6.0: found all the same, but not for a camera.</summary>
    [Theory]
    [InlineData("4d36e96c-e325-11ce-bfc1-08002be10318", true)]
    [InlineData("ca3e7ab9-b4c3-4ae6-8251-579ef933890f", false)]
    public async Task WindowsGeneralDriver_DoesNotHideTheMakersLowerVersion(string deviceClass, bool offered)
    {
        const string Codec = @"HDAUDIO\FUNC_01&VEN_1234&DEV_0001";
        var older = Driver(Codec, "6.0.1.1", [Codec], date: "2025-01-01");
        var newest = Driver(Codec, "6.0.2.1", [Codec], date: "2025-06-01");
        using var source = Source();
        var device = new Device
        {
            InstanceId = "sound",
            ClassGuid = new Guid(deviceClass),
            HardwareIds = [Codec],
            CompatibleIds = [@"HDAUDIO\FUNC_01"],
            Driver = new InstalledDriver { Version = "10.0.26100.1", Date = new DateOnly(2026, 10, 25), Provider = "Microsoft", InfPath = "hdaudio.inf", MatchingDeviceId = @"HDAUDIO\FUNC_01" },
        };

        var candidates = await source.FindCandidatesAsync(device, _win11, Ct);

        Assert.Equal(offered ? newest.ToString("D") : null, Best(device, candidates)?.Candidate.Id);
        Assert.Equal(offered, _service.Asked.Any(a => a.Ids.Contains(older)));
    }

    [Theory]
    [InlineData("Windows Server 2025 and later, Servicing Drivers")]
    [InlineData("Windows 11 Client, version 26H1 and later, Servicing Drivers")]
    public async Task RowsForAnotherWindows_AreLeftOut(string products)
    {
        Driver(Subsys, "2.0", [Subsys], products: products);
        using var source = Source();

        Assert.Empty(await source.FindCandidatesAsync(Dev(match: Subsys), _win11, Ct));
        Assert.Empty(_service.Asked);
    }

    [Fact]
    public async Task DeviceWithoutADriver_GetsAnyFittingVersion()
    {
        Driver(Subsys, "0.5", [Subsys]);
        using var source = Source();
        var device = Dev(version: null);

        Assert.NotNull(Best(device, await source.FindCandidatesAsync(device, _win11, Ct)));
    }

    [Fact]
    public async Task ServiceDown_TheDetailsPageAnswersInstead()
    {
        _service.Down = HttpStatusCode.ServiceUnavailable;
        var recorded = new FakeHandler(uri => uri.AbsolutePath == "/Search.aspx"
            ? FakeHandler.Html(Query(uri) == Fixtures.Ax210Subsys ? Fixtures.SearchAx210 : Fixtures.SearchNoResults)
            : FakeHandler.Html(DetailsPageOf(uri)));
        using var source = Source(recorded);
        var device = OlderAx210();

        var found = await source.FindAsync([device], _win11, leaveOut: null, searched: null, Ct);

        // The recorded page has the newest version once per Windows version; the first details page settles it.
        Assert.Equal(new DriverVersion(24, 40, 0, 4), Best(device, found[device].Candidates)?.Candidate.Version);
        Assert.Single(recorded.Requests, u => u.AbsolutePath == "/ScopedViewInline.aspx");
    }

    [Fact]
    public async Task ServiceDown_ReadsOnlyAFewDetailsPages()
    {
        _service.Down = HttpStatusCode.ServiceUnavailable;
        for (int i = 0; i < 10; i++)
        {
            Driver(Subsys, $"{i + 2}.0", [Subsys]);
        }

        // Every details page is gone, which says nothing about the device.
        using var catalog = new FakeHandler(uri => uri.AbsolutePath == "/Search.aspx"
            ? FakeHandler.Html(Page(Query(uri)))
            : new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("/Thanks.aspx?id=190", UriKind.Relative) } });
        using var source = Source(catalog);
        var device = Dev(match: Subsys);

        var found = await source.FindAsync([device], _win11, leaveOut: null, searched: null, Ct);

        // Most of its drivers were never looked at, so "nothing found" would be wrong.
        Assert.Empty(found[device].Candidates);
        Assert.NotNull(found[device].Error);
        Assert.Equal(MicrosoftUpdateCatalogSource.MaxDetailsPages, catalog.Requests.Count(u => u.AbsolutePath == "/ScopedViewInline.aspx"));
    }

    /// <summary>The recorded details page, for whichever of the driver's updates (one per Windows version) is asked for.</summary>
    private static string DetailsPageOf(Uri uri) =>
        Fixtures.DetailsAx210.Replace(Fixtures.Ax210UpdateId, uri.Query.Split('=')[^1], StringComparison.OrdinalIgnoreCase);

    /// <summary>The dev PC's AX210 with an older driver than the catalog's newest.</summary>
    private static Device OlderAx210()
    {
        var device = Fixtures.DevPcAx210();
        return device with { Driver = device.Driver! with { Version = "24.20.0.4", Date = new DateOnly(2026, 1, 6) } };
    }

    [Fact]
    public async Task RecordedSearchAndDescriptions_FitTogether()
    {
        _service.AddRecorded("sync-ax210.xml");
        using var catalog = new FakeHandler(uri => FakeHandler.Html(Query(uri) == Fixtures.Ax210Subsys ? Fixtures.SearchAx210 : Fixtures.SearchNoResults));
        using var source = Source(catalog);
        var device = OlderAx210();

        var best = Best(device, await source.FindCandidatesAsync(device, _win11, Ct));

        Assert.Equal(new DriverVersion(24, 40, 0, 4), best?.Candidate.Version);
        Assert.Equal(Fixtures.Ax210Subsys, best?.MatchedId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new DateOnly(2026, 4, 13), best?.Candidate.Date);

        // The recorded page says "of 1000", so it is asked for again, by Windows release.
        Assert.Equal(["", " 25H2", " 22H2", " Vibranium"], catalog.Requests.Select(u => Query(u)[Fixtures.Ax210Subsys.Length..]));
    }

    [Fact]
    public async Task BusySearch_IsReportedNextToWhatTheOthersFound()
    {
        var update = Driver(General, "2.0", [General]);
        using var catalog = new FakeHandler(uri => FakeHandler.Html(Query(uri) == Subsys ? Fixtures.SearchBusy : Page(Query(uri))));
        using var source = Source(catalog);
        var device = Dev();

        var found = await source.FindAsync([device], _win11, leaveOut: null, searched: null, Ct);

        Assert.IsType<SourceBusyException>(found[device].Error);
        Assert.Equal(update.ToString(), Best(device, found[device].Candidates)?.Candidate.Id);
        Assert.True(source.Answered);
    }

    [Fact]
    public async Task OneFailedDevice_DoesNotStopTheOthers()
    {
        Driver(Subsys, "2.0", [Subsys]);
        using var catalog = new FakeHandler(uri => Query(uri) == Subsys ? FakeHandler.Html(Page(Subsys)) : new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var source = Source(catalog);
        var good = Dev(match: Subsys);
        var bad = new Device { InstanceId = "2", HardwareIds = [@"USB\VID_1&PID_1"], ProblemCode = 28 };

        var found = await source.FindAsync([good, bad], _win11, leaveOut: null, searched: null, Ct);

        Assert.Null(found[good].Error);
        Assert.NotNull(Best(good, found[good].Candidates));
        Assert.IsType<SourceException>(found[bad].Error);
        await Assert.ThrowsAsync<SourceException>(() => source.FindCandidatesAsync(bad, _win11, Ct));
    }

    [Fact]
    public async Task NewestUpdateWithoutADescription_IsReadFromItsDetailsPage()
    {
        // The service doesn't know the newest one; the older one it does know must not win because of that.
        var newest = Driver(Fixtures.Ax210Subsys, "24.40.0.4", [], described: false);
        Driver(Fixtures.Ax210Subsys, "24.30.0.1", [Fixtures.Ax210Subsys], date: "2026-03-01");
        using var catalog = new FakeHandler(uri => FakeHandler.Html(uri.AbsolutePath == "/Search.aspx" ? Page(Query(uri)) : DetailsPageOf(uri)));
        using var source = Source(catalog);
        var device = OlderAx210();

        var found = await source.FindCandidatesAsync(device, _win11, Ct);

        Assert.Equal(newest.ToString(), Best(device, found)?.Candidate.Id);
    }

    /// <summary>A full first page of <paramref name="version"/>; by default the catalog has more matches than it looks at.</summary>
    private void FullPage(string query, string version = "1.0", int total = 1000, bool oneDate = false)
    {
        for (int i = 0; i < MicrosoftUpdateCatalogSource.RowsPerPage; i++)
        {
            Driver(query, version, [Subsys], date: oneDate ? "1968-07-18" : i == 0 ? "2026-04-12" : "2026-04-11");
        }

        _totals[query.Split('|')[0]] = total;
    }

    [Theory]
    [InlineData(Subsys + " 25H2")]
    [InlineData(Subsys + " 25H2 2026")]
    public async Task CutSearch_IsAskedAgainForThisWindowsAndThisYear(string whereTheNewestIs)
    {
        FullPage(Subsys);
        FullPage(Subsys + " 25H2");
        FullPage(Subsys + " 25H2 2026");
        var newest = Driver(whereTheNewestIs, "2.0", [Subsys], date: "2026-10-24");
        using var source = Source();
        var device = Dev(match: Subsys);

        var found = await source.FindCandidatesAsync(device, _win11, Ct);

        Assert.Equal(newest.ToString(), Best(device, found)?.Candidate.Id);
        Assert.Equal([Subsys, Subsys + " 25H2", Subsys + " 25H2 2026"], Searches);
    }

    [Fact]
    public async Task FullPageThatShowsAllMatchesByDate_IsNotAskedAgain()
    {
        FullPage(Subsys, total: 999);
        using var source = Source();

        await source.FindCandidatesAsync(Dev(match: Subsys), _win11, Ct);

        Assert.Equal([Subsys], Searches);
    }

    [Fact]
    public async Task CutSearch_AllDriversForThisWindowsShown_AsksForNothingMore()
    {
        FullPage(Subsys);
        FullPage(Subsys + " 25H2", total: 173);
        var newest = Driver(Subsys + " 25H2", "2.0", [Subsys], date: "2026-10-24");
        using var source = Source();
        var device = Dev(match: Subsys);

        Assert.Equal(newest.ToString(), Best(device, await source.FindCandidatesAsync(device, _win11, Ct))?.Candidate.Id);
        Assert.Equal([Subsys, Subsys + " 25H2"], Searches);
    }

    [Fact]
    public async Task CutSearch_OlderDevice_IsAskedForTheWindowsItsDriversAreFor()
    {
        // As an Intel HD 620 on 2026-12-24: nothing for 25H2, the newest driver is published for Windows 10 and Windows 11 22H2.
        FullPage(Subsys);
        Driver(Subsys + " 22H2", "1.0", [Subsys]);
        FullPage(Subsys + " Vibranium", total: 250);
        var newest = Driver(Subsys + " Vibranium", "2.0", [Subsys], date: "2026-09-01", products: "Windows 10, Vibranium and later, Servicing Drivers");
        using var source = Source();
        var device = Dev(match: Subsys);

        Assert.Equal(newest.ToString(), Best(device, await source.FindCandidatesAsync(device, _win11, Ct))?.Candidate.Id);
        Assert.Equal([Subsys, Subsys + " 25H2", Subsys + " 22H2", Subsys + " Vibranium"], Searches);
    }

    [Fact]
    public async Task CutSearch_NewerWindows_WithDriversOfItsOwn_IsAskedForThemFirst()
    {
        const string products = "Windows 11 Client, version 31H2 and later, Servicing Drivers";
        var future = _win11 with { Build = 31000, Release = "31H2" };
        FullPage(Subsys);
        FullPage(Subsys + " 25H2", total: 173);
        Driver("31H2 Servicing Drivers", "9.0", [@"PCI\OTHER"], products: products);
        var newest = Driver(Subsys + " 31H2", "2.0", [Subsys], date: "2031-10-24", products: products);
        using var source = Source();
        var device = Dev(match: Subsys);

        Assert.Equal(newest.ToString(), Best(device, await source.FindCandidatesAsync(device, future, Ct), future)?.Candidate.Id);
        Assert.Equal([Subsys, "31H2 Servicing Drivers", Subsys + " 31H2", Subsys + " 25H2"], Searches);
    }

    [Fact]
    public async Task CutSearch_NewerWindows_WithAFullPageOfItsOwn_StillLooksAtTheOneBefore()
    {
        // As Realtek's sound component on 26H1 (2026-12-25): 25 drivers for that release, and a newer one only for 25H2.
        const string products = "Windows 11 Client, version 31H2 and later, Servicing Drivers";
        var future = _win11 with { Build = 31000, Release = "31H2" };
        FullPage(Subsys);
        FullPage(Subsys + " 31H2", total: 173);
        Driver("31H2 Servicing Drivers", "9.0", [@"PCI\OTHER"], products: products);
        FullPage(Subsys + " 25H2", total: 173);
        var newest = Driver(Subsys + " 25H2", "2.0", [Subsys], date: "2031-11-12");
        using var source = Source();
        var device = Dev(match: Subsys);

        Assert.Equal(newest.ToString(), Best(device, await source.FindCandidatesAsync(device, future, Ct), future)?.Candidate.Id);
    }

    [Fact]
    public async Task CutSearch_NewerWindows_WithoutDriversOfItsOwn_CostsOneSearchForAllDevices()
    {
        var future = _win11 with { Build = 31000, Release = "31H2" };
        FullPage(Subsys);
        FullPage(General);
        FullPage(Subsys + " 25H2", total: 173);
        FullPage(General + " 25H2", total: 173);
        using var source = Source();

        await source.FindCandidatesAsync(Dev(), future, Ct);

        Assert.Equal([Subsys, General, "31H2 Servicing Drivers", Subsys + " 25H2", General + " 25H2"], Searches.OrderBy(s => s.Contains(' ', StringComparison.Ordinal)).ThenBy(s => !s.StartsWith("31H2", StringComparison.Ordinal)).ThenBy(s => !s.StartsWith(Subsys, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ProductNobodyCanRead_IsNotOffered_ButWindowsUpdatesDriverIsFound()
    {
        const string products = "Windows 13 Home, release 2033 and later, Drivers";
        Driver(Subsys, "2.0.0.0", [Subsys], products: products);
        var wanted = Driver($"{Subsys} 2.0.0.0", "2.0.0.0", [Subsys], products: products);
        using var source = Source();
        var device = Dev(match: Subsys);

        Assert.Null(Best(device, await source.FindCandidatesAsync(device, _win11, Ct)));

        var exact = await source.FindExactAsync(Subsys, new DriverVersion(2, 0, 0, 0), _win11, Ct);

        Assert.Equal(wanted.ToString(), exact?.Id);
        Assert.NotNull(Best(device, [exact!]));
    }

    [Fact]
    public async Task FindExact_SameDriverListedForANewerWindowsToo_TakesTheOneForThisWindows()
    {
        Driver($"{Subsys} 2.0.0.0", "2.0.0.0", [Subsys], date: "2026-12-01", products: "Windows 11 Client, version 26H1 and later, Servicing Drivers");
        var wanted = Driver($"{Subsys} 2.0.0.0", "2.0.0.0", [Subsys], date: "2026-01-01");
        using var source = Source();

        Assert.Equal(wanted.ToString(), (await source.FindExactAsync(Subsys, new DriverVersion(2, 0, 0, 0), _win11 with { Release = "26H2" }, Ct))?.Id);
    }

    [Fact]
    public async Task CutSearch_FewDriversThisYear_AsksForTheYearBeforeToo()
    {
        FullPage(Subsys);
        FullPage(Subsys + " 25H2");
        Driver(Subsys + " 25H2 2026", "1.0", [Subsys]);
        var newest = Driver(Subsys + " 25H2 2025", "2.0", [Subsys], date: "2025-12-20");
        using var source = Source();
        var device = Dev(match: Subsys);

        Assert.Equal(newest.ToString(), Best(device, await source.FindCandidatesAsync(device, _win11, Ct))?.Candidate.Id);
    }

    [Fact]
    public async Task CutSearch_OfOneDate_IsAskedAgainByVersion()
    {
        FullPage(Subsys, "10.1.1.0", oneDate: true);
        FullPage(Subsys + " 25H2|version", "10.1.1.0", total: 173, oneDate: true);
        var newest = Driver(Subsys + " 25H2|version", "10.1.34.13", [Subsys], date: "1968-07-18");
        using var source = Source();
        var device = Dev(match: Subsys) with { Driver = new InstalledDriver { Version = "10.1.1.1", Date = new DateOnly(1968, 7, 18), InfPath = "oem1.inf", MatchingDeviceId = Subsys } };

        Assert.Equal(newest.ToString(), Best(device, await source.FindCandidatesAsync(device, _win11, Ct))?.Candidate.Id);
        Assert.Equal([Subsys, Subsys + " 25H2|version"], Searches);
    }

    [Fact]
    public async Task CutSearch_SecondSearchBusy_IsNotUpToDate()
    {
        FullPage(Subsys);
        using var catalog = new FakeHandler(uri => FakeHandler.Html(Query(uri).EndsWith(" 25H2", StringComparison.Ordinal) ? Fixtures.SearchBusy : Page(Query(uri))));
        using var source = Source(catalog);
        var device = Dev(match: Subsys);

        Assert.IsType<SourceBusyException>((await source.FindAsync([device], _win11, leaveOut: null, searched: null, Ct))[device].Error);
    }

    [Fact]
    public async Task CutSearch_SecondSearchLeftOutForNow_KeepsWhatTheFirstFound()
    {
        var pace = new CatalogPace();
        pace.Skip(new Uri(CatalogClient.BaseUri, MicrosoftUpdateCatalogSource.SearchUrl(Subsys + " 25H2")).AbsoluteUri);
        FullPage(Subsys, "2.0");
        using var source = Source(pace: pace);
        var device = Dev(match: Subsys);

        var found = (await source.FindAsync([device], _win11, leaveOut: null, searched: null, Ct))[device];
        Assert.Null(found.Error);
        Assert.NotNull(Best(device, found.Candidates));

        // Nothing newer: the search that was left out could have had it.
        var newer = device with { Driver = device.Driver! with { Version = "5.0" } };
        using var again = Source(pace: pace);
        Assert.NotNull((await again.FindAsync([newer], _win11, leaveOut: null, searched: null, Ct))[newer].Error);
    }

    [Fact]
    public async Task PageFullOfOneDate_SecondSearchBusy_IsNotUpToDate()
    {
        for (int i = 0; i < MicrosoftUpdateCatalogSource.RowsPerPage; i++)
        {
            Driver(Subsys, "1.0", [Subsys], date: "1968-07-18");
        }

        using var catalog = new FakeHandler(uri => FakeHandler.Html(Query(uri).EndsWith("|version", StringComparison.Ordinal) ? Fixtures.SearchBusy : Page(Query(uri))));
        using var source = Source(catalog);
        var device = Dev(match: Subsys);

        Assert.IsType<SourceBusyException>((await source.FindAsync([device], _win11, leaveOut: null, searched: null, Ct))[device].Error);
    }

    [Fact]
    public async Task SkippedSearch_IsAnErrorOnlyWithoutAnUpdate()
    {
        var pace = new CatalogPace();
        pace.Skip(new Uri(CatalogClient.BaseUri, MicrosoftUpdateCatalogSource.SearchUrl(Subsys)).AbsoluteUri);
        Driver(General, "2.0", [General]);
        using var source = Source(pace: pace);
        var device = Dev();

        var found = await source.FindAsync([device], _win11, leaveOut: null, searched: null, Ct);

        Assert.Null(found[device].Error);
        Assert.NotNull(Best(device, found[device].Candidates));
        Assert.Equal([General], Searches);

        // Nothing newer under the other ID: that is not the whole answer.
        var newer = device with { Driver = device.Driver! with { Version = "5.0" } };
        using var again = Source(pace: pace);
        var error = (await again.FindAsync([newer], _win11, leaveOut: null, searched: null, Ct))[newer].Error;
        Assert.NotNull(error);
        Assert.IsNotType<SourceBusyException>(error);
    }

    [Fact]
    public async Task SecondRun_IsAnsweredFromTheCache()
    {
        Driver(Subsys, "2.0", [Subsys]);
        var cache = new ResponseCache(_dir, TimeSpan.FromHours(1));
        var device = Dev(match: Subsys);
        using (var first = Source(cache: cache))
        {
            await first.FindCandidatesAsync(device, _win11, Ct);
        }

        using var offline = new FakeHandler(_ => throw new InvalidOperationException("network used"));
        _service.Asked.Clear();
        using var second = Source(offline, cache);

        Assert.NotNull(Best(device, await second.FindCandidatesAsync(device, _win11, Ct)));
        Assert.Empty(offline.Requests);
        Assert.Empty(_service.Asked);
        Assert.False(second.Answered);
    }

    [Fact]
    public async Task ErrorNobodyExpects_IsOneDevicesOwn()
    {
        const string other = @"PCI\VEN_1234&DEV_0002";
        var newest = Driver(Subsys, "2.0", [Subsys]);
        using var handler = new FakeHandler(uri => Query(uri).StartsWith(other, StringComparison.Ordinal) ? throw new InvalidOperationException("surprise") : FakeHandler.Html(Page(Query(uri))));
        using var source = Source(handler);
        var (good, bad) = (Dev(match: Subsys), Dev(instance: "2") with { HardwareIds = [other] });

        var found = await source.FindAsync([good, bad], _win11, leaveOut: null, searched: null, Ct);

        Assert.Equal(newest.ToString(), Best(good, found[good].Candidates)?.Candidate.Id);
        Assert.Null(found[good].Error);
        Assert.Equal(SourceProblem.Own, SourceProblems.Of(found[bad].Error!));
    }

    [Fact]
    public async Task SameSearchTwice_IsSentOnce()
    {
        Driver(Subsys, "2.0", [Subsys]);
        using var source = Source();

        await source.FindAsync([Dev(match: Subsys), Dev(match: Subsys, instance: "2")], _win11, leaveOut: null, searched: null, Ct);

        Assert.Equal([Subsys], Searches);
    }

    [Fact]
    public async Task FindExact_AsksForTheIdAndTheVersionTogether()
    {
        // The newest page of the ID alone would not show this old version.
        var wanted = Driver($"{General} 2.0.0.0", "2.0.0.0", [General]);
        Driver($"{General} 2.0.0.0", "2.0.0.0", [@"PCI\OTHER"]);
        using var source = Source();

        var found = await source.FindExactAsync(General, new DriverVersion(2, 0, 0, 0), _win11, Ct);
        var missing = await source.FindExactAsync(General, new DriverVersion(99, 0, 0, 0), _win11, Ct);

        Assert.Equal(wanted.ToString(), found?.Id);
        Assert.Null(missing);
        Assert.Equal([$"{General} 2.0.0.0", $"{General} 99.0.0.0"], Searches);
    }

    [Fact]
    public async Task FindExact_ServiceDown_ReadsTheDetailsPage()
    {
        _service.Down = HttpStatusCode.ServiceUnavailable;
        using var recorded = new FakeHandler(uri => FakeHandler.Html(uri.AbsolutePath == "/Search.aspx" ? Fixtures.SearchAx210 : DetailsPageOf(uri)));
        using var source = Source(recorded);

        var found = await source.FindExactAsync(Fixtures.Ax210Subsys, new DriverVersion(24, 40, 0, 4), new TargetPlatform("amd64", 10, 0, 26100), Ct);

        Assert.Equal(new DriverVersion(24, 40, 0, 4), found?.Version);
        Assert.Contains(Fixtures.Ax210Subsys, found!.HardwareIds, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FindExact_SearchLeftOutForNow_IsNotNothingFound()
    {
        var pace = new CatalogPace();
        pace.Skip(new Uri(CatalogClient.BaseUri, MicrosoftUpdateCatalogSource.SearchUrl($"{General} 2.0.0.0")).AbsoluteUri);
        using var source = Source(pace: pace);

        await Assert.ThrowsAnyAsync<SourceException>(() => source.FindExactAsync(General, new DriverVersion(2, 0, 0, 0), _win11, Ct));
    }

    [Fact]
    public async Task FindExact_IdWithBraces_SendsNothing()
    {
        using var source = Source();

        Assert.Null(await source.FindExactAsync(@"BTHENUM\{0000110a-0000-1000-8000-00805f9b34fb}_VID&0001000f", new DriverVersion(1, 0, 0, 0), _win11, Ct));
        Assert.Empty(_catalog.Requests);
    }

    [Fact]
    public async Task GetDownload_ComesFromTheServiceLiveEveryTime()
    {
        var id = Driver(Subsys, "2.0", [Subsys]);
        using var source = Source(cache: new ResponseCache(_dir, TimeSpan.FromHours(1)));
        await source.FindCandidatesAsync(Dev(match: Subsys), _win11, Ct);
        _service.Asked.Clear();

        var download = await source.GetDownloadAsync(id, Ct);
        await source.GetDownloadAsync(id, Ct);

        Assert.Equal(2, _service.Asked.Count);
        Assert.Equal($"https://catalog.s.download.windowsupdate.com/d/msdownload/update/driver/drvs/2026/01/{id}_00.cab", download.Url.AbsoluteUri);
    }

    [Theory]
    [InlineData("n/a", "Realtek - Net - 1168.10.720.2022", "1168.10.720.2022")]
    [InlineData("n/a", "AMD - UCM - 1.0.0.33", "1.0.0.33")]
    [InlineData("", "Intel System Driver Update (2603.9.4.0)", "2603.9.4.0")]
    [InlineData("24.40.0.4", "Intel net Driver Update (99.0.0.0)", "24.40.0.4")]
    public void VersionOf_FieldFirstThenTitle(string field, string title, string expected) =>
        Assert.Equal(DriverVersion.ParseOrNull(expected), MicrosoftUpdateCatalogSource.VersionOf(field, title));

    [GeneratedRegex(@"[?&]q=(?<q>[^&]*)&scol=(?<sort>\w+)&")]
    private static partial Regex QueryPattern();
}
