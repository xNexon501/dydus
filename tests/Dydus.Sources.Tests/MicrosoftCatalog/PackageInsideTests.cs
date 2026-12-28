using System.Globalization;
using System.Net;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

/// <summary>A wired Realtek adapter whose board the catalog's descriptions leave out, although the INF in the package names it.</summary>
public sealed class PackageInsideTests : IDisposable
{
    private const string Win11 = "Windows 11 Client, version 25H2 and later, Servicing Drivers";
    private const string Win10 = "Windows 10, Vibranium and later, Servicing Drivers";
    private const string Chip = @"PCI\VEN_10EC&DEV_8168";
    private const string Board = Chip + "&SUBSYS_E0001458&REV_16";
    private const string OtherBoard = Chip + "&SUBSYS_00011043&REV_15";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"));
    private readonly FakeSyncService _service = new();
    private readonly Dictionary<string, List<(Guid Id, string Version, string Products, string Size)>> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, byte[]> _files = [];
    private readonly FakeHandler _catalog;
    private readonly FakeHandler _downloads;

    public PackageInsideTests()
    {
        _catalog = new FakeHandler(uri => FakeHandler.Html(Page(Uri.UnescapeDataString(uri.Query.Split("q=")[1].Split('&')[0]))));
        _downloads = new FakeHandler(uri => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(_files[Guid.Parse(uri.Segments[^1].Split('_')[0], CultureInfo.InvariantCulture)]),
        });
    }

    public void Dispose()
    {
        _service.Dispose();
        _catalog.Dispose();
        _downloads.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private string Page(string query) => !_pages.TryGetValue(query, out var rows) ? Fixtures.SearchNoResults
        : $"<span id=\"ctl00_catalogBody_searchDuration\">1 - {rows.Count} of {rows.Count} (page 1 of 1)</span><table id=\"ctl00_catalogBody_updateMatches\">"
            + string.Concat(rows.Select((r, i) => string.Concat(new[] { $"Realtek Net Driver Update ({r.Version})", r.Products, "Drivers (Networking)", $"6/{28 - i}/2026", r.Version, $"359 KB <span id=\"{r.Id}_originalSize\">{r.Size}</span>" }
                .Select((cell, c) => $"<td id=\"{r.Id}_C{c + 1}_R{i}\">{cell}</td>")))) + "</table>";

    private static string Inf(string version, params string[] ids) => $"""
        [Version]
        Signature = "$Windows NT$"
        Class = Net
        ClassGuid = {"{4d36e972-e325-11ce-bfc1-08002be10318}"}
        Provider = Realtek
        CatalogFile = rt.cat
        DriverVer = 06/03/2026,{version}
        [Manufacturer]
        Realtek = Realtek, NTamd64.10.0
        [Realtek.NTamd64.10.0]
        {string.Join("\n", ids.Select(id => $"Adapter = Install, {id}"))}
        """;

    /// <summary>A package in the search for the chip. The catalog describes it for another board; its INF names <paramref name="inside"/>.</summary>
    private Guid Package(string version, string[] inside, string query = Chip, string products = Win11, string system = "amd64.10.0", string size = "367616", string? infVersion = null)
    {
        byte[] file = TestCabinet.Make(("rt.cat", "catalog"), ("rt68cx21x64.inf", Inf(infVersion ?? version, inside)), ("rt68cx21x64.sys", "driver"));
        var id = _service.Add($"Realtek Net Driver Update ({version})", version, "2026-06-03", [OtherBoard], system, package: file);
        _files[id] = file;
        if (!_pages.TryGetValue(query, out var rows))
        {
            _pages[query] = rows = [];
        }

        rows.Add((id, version, products, size));
        return id;
    }

    private static Device Lan(string? version = "1168.28.1224.2025", string date = "2025-12-24") => new()
    {
        InstanceId = "PCI\\1",
        FriendlyName = "Realtek Gaming GbE Family Controller",
        ClassGuid = RealtekLan.NetClass,
        ClassName = "Net",
        HardwareIds = [Board, Chip + "&SUBSYS_E0001458", Chip + "&CC_020000", Chip + "&CC_0200"],
        CompatibleIds = [Chip + "&REV_16", Chip, @"PCI\VEN_10EC&CC_0200"],
        Driver = version is null ? null : new InstalledDriver { Version = version, Date = DateOnly.Parse(date, CultureInfo.InvariantCulture), InfPath = "oem1.inf", MatchingDeviceId = Board },
    };

    private async Task<DriverOffer?> CheckAsync(Device device, ResponseCache? cache = null)
    {
        // Disposing the source would dispose the shared fakes, so it is left to the test's end.
        var source = new MicrosoftUpdateCatalogSource(
            new CatalogClient(() => _catalog, cache, TimeSpan.Zero), new SyncServiceClient(_service), cache, new DateOnly(2026, 12, 24), new PackageInside(_downloads));
        var found = (await source.FindAsync([device], _win11, leaveOut: null, searched: null, TestContext.Current.CancellationToken))[device];
        Assert.Null(found.Error);
        return DriverRanker.Check(device, _win11, found.Candidates).Best;
    }

    [Fact]
    public async Task TheInfNamesTheBoard_TheDescriptionDoesNot_IsOffered()
    {
        var id = Package("1168.31.603.2026", [OtherBoard, Board]);

        var offer = await CheckAsync(Lan());

        Assert.Equal(id.ToString("D"), offer!.Candidate.Id);
        Assert.Equal(Board, offer.MatchedId);
        Assert.Equal(new DateOnly(2026, 6, 3), offer.Candidate.Date);
        Assert.Equal("Realtek", offer.Candidate.Provider);
        Assert.Single(_downloads.Requests);
    }

    [Fact]
    public async Task TheInfDoesNotNameTheBoard_TheNextVersionIsOpened_AndNoThird()
    {
        Package("1168.33.1.1", [OtherBoard]);
        var second = Package("1168.32.1.1", [Board]);
        Package("1168.31.1.1", [Board]);

        Assert.Equal(second.ToString("D"), (await CheckAsync(Lan()))!.Candidate.Id);
        Assert.Equal(2, _downloads.Requests.Count);
    }

    [Fact]
    public async Task NeitherOfTwo_NothingIsOffered()
    {
        Package("1168.33.1.1", [OtherBoard]);
        Package("1168.32.1.1", [OtherBoard]);
        Package("1168.31.1.1", [Board]);

        Assert.Null(await CheckAsync(Lan()));
        Assert.Equal(2, _downloads.Requests.Count);
    }

    /// <summary>Every check would otherwise download it again, also when it does not fit.</summary>
    [Theory]
    [InlineData(Board)]
    [InlineData(OtherBoard)]
    public async Task ASecondCheck_KnowsItFromTheCache(string inside)
    {
        Package("1168.31.603.2026", [inside]);
        var cache = new ResponseCache(_dir, TimeSpan.FromHours(1));

        var first = await CheckAsync(Lan(), cache);
        var second = await CheckAsync(Lan(), cache);

        Assert.Equal(first?.Candidate.Id, second?.Candidate.Id);
        Assert.Single(_downloads.Requests);
    }

    [Fact]
    public async Task SeveralUpdatesOfOneVersion_OneIsOpened_AndNotTheOneForArm()
    {
        Package("1168.31.603.2026", [Board], system: "arm64.10.0");
        var fits = Package("1168.31.603.2026", [Board]);
        Package("1168.31.603.2026", [Board]);

        Assert.Equal(fits.ToString("D"), (await CheckAsync(Lan()))!.Candidate.Id);
        Assert.Single(_downloads.Requests);
    }

    [Fact]
    public async Task TheOlderLine_IsLookedForAmongTheDriversForWindows10()
    {
        Package("1168.31.603.2026", [Board]);
        var own = Package("10.80.407.2026", [Board], query: Chip + " Vibranium", products: Win10);

        Assert.Equal(own.ToString("D"), (await CheckAsync(Lan("10.50.511.2021", "2021-05-11")))!.Candidate.Id);
    }

    [Fact]
    public async Task UpToDate_OtherwiseTooLarge_NothingIsDownloaded()
    {
        Package("1168.28.1224.2025", [Board]);
        Package("1168.40.1.1", [Board], size: "50000000");

        Assert.Null(await CheckAsync(Lan()));
        Assert.Empty(_downloads.Requests);
    }

    /// <summary>A fresh Windows: no driver, so no setup class either.</summary>
    [Fact]
    public async Task AnAdapterWithoutADriver_GetsTheNewest()
    {
        var id = Package("1168.31.603.2026", [Board]);

        Assert.Equal(id.ToString("D"), (await CheckAsync(Lan(null) with { ClassGuid = null, ClassName = null }))!.Candidate.Id);
    }

    [Fact]
    public async Task ADamagedDownload_IsNotUsed()
    {
        var id = Package("1168.31.603.2026", [Board]);
        _files[id] = TestCabinet.Make(("rt68cx21x64.inf", Inf("1168.99.1.1", Board)));

        Assert.Null(await CheckAsync(Lan()));
        Assert.Single(_downloads.Requests);
    }

    /// <summary>The headers came and then nothing more: the check must go on without the package.</summary>
    [Fact]
    public async Task ABodyThatStopsComing_DoesNotHoldUpTheCheck()
    {
        Package("1168.31.603.2026", [Board]);
        using var stalled = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) });
        var source = new MicrosoftUpdateCatalogSource(
            new CatalogClient(() => _catalog, null, TimeSpan.Zero), new SyncServiceClient(_service), null, new DateOnly(2026, 12, 24), new PackageInside(stalled, timeout: TimeSpan.FromMilliseconds(50)));

        var found = (await source.FindAsync([Lan()], _win11, leaveOut: null, searched: null, TestContext.Current.CancellationToken)).Values.Single();

        Assert.Null(found.Error);
        Assert.Equal(2, stalled.Requests.Count);
    }

    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Fact]
    public async Task AnotherMakersAdapter_IsNotLookedInto()
    {
        Package("1168.31.603.2026", [Board]);

        await CheckAsync(Lan() with { ClassGuid = Guid.Empty });

        Assert.Empty(_downloads.Requests);
    }

    [Fact]
    public void Cabinet_OnlyTheAskedFile_AndExactlyOne()
    {
        Assert.Equal("inf"u8, MemoryCabinet.UnpackOnly(TestCabinet.Make(("a.sys", "driver"), ("B.INF", "inf"), ("c.cat", "catalog")), ".inf", 100));
        Assert.Contains("more than one .inf", Assert.Throws<SourceException>(() => MemoryCabinet.UnpackOnly(TestCabinet.Make(("a.inf", "1"), ("b.inf", "2")), ".inf", 100)).Message, StringComparison.Ordinal);
        Assert.Throws<SourceException>(() => MemoryCabinet.UnpackOnly(TestCabinet.Make(("a.sys", "1")), ".inf", 100));
        Assert.Throws<SourceException>(() => MemoryCabinet.UnpackOnly(TestCabinet.Make(("a.inf", "longer")), ".inf", 3));
    }
}
