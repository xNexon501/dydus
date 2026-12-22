using System.Net;
using System.Text;
using Dydus.Core.Drivers;
using Dydus.Core.Inf;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class SyncServiceTests
{
    private static readonly TargetPlatform _x64 = new("amd64", 10, 0, 26300);
    private static readonly Guid _ax210 = new(Fixtures.Ax210UpdateId);
    private static readonly Guid _extension = new("4202bc5e-452f-4ec2-8bfe-b41022bebf2e");

    private static IReadOnlyList<SyncUpdate> Parse(string answer, out IReadOnlyList<string> problems)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(answer));
        return SyncServiceParser.ParseUpdates(stream, SyncServiceClient.MaxResponseBytes, out problems);
    }

    [Fact]
    public void ParseUpdates_PackedDescriptions_AreReadLikeTheDetailsPage()
    {
        var updates = Parse(Fixtures.Catalog("sync-ax210.xml"), out var problems);

        Assert.Empty(problems);
        Assert.Equal(5, updates.Count);
        var details = Assert.Single(updates.Single(u => u.Metadata.UpdateId == _ax210).Metadata.For(_x64));

        // The same update's details page, recorded three weeks earlier, says the same about everything the ranking uses.
        var page = CatalogParser.ParseDetails(Fixtures.DetailsAx210, _ax210);
        Assert.Equal((page.Title, page.Version, page.Date, page.Provider), (details.Title, details.Version, details.Date, details.Provider));
        Assert.Equal(["amd64"], details.Architectures);
        Assert.Equal(page.HardwareIds.Order(StringComparer.OrdinalIgnoreCase), details.HardwareIds.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseUpdates_PlainDescription_NamesTheExtensionInItsTitleOnly()
    {
        var update = Assert.Single(Parse(Fixtures.Catalog("sync-huawei-extension.xml"), out _));

        Assert.Equal(_extension, update.Metadata.UpdateId);
        Assert.True(UpdateTitle.IsExtension(update.Metadata.Title));
        var driver = Assert.Single(update.Metadata.For(_x64));
        Assert.Equal("Other Hardware", driver.DriverClass);
        Assert.Contains(driver.HardwareIds, id => id.StartsWith(@"INTELAUDIO\CTLR_DEV_51C8", StringComparison.Ordinal));
    }

    [Fact]
    public void ToDownload_UsesTheHttpsHostWithTheSamePath()
    {
        var update = Assert.Single(Parse(Fixtures.Catalog("sync-huawei-extension.xml"), out _));

        var download = SyncServiceParser.ToDownload(update);

        Assert.StartsWith("http://download.windowsupdate.com/", update.Files[0].Url, StringComparison.Ordinal);
        Assert.Equal("https://catalog.s.download.windowsupdate.com", download.Url.GetLeftPart(UriPartial.Authority));
        Assert.Equal(new Uri(update.Files[0].Url!).AbsolutePath, download.Url.AbsolutePath);
        Assert.Equal(download.Url.Segments[^1], download.FileName);
        Assert.Equal(32, download.Sha256?.Length);
        Assert.Equal(20, download.Sha1?.Length);
    }

    [Theory]
    [InlineData("http://evil.example/a.cab")]
    [InlineData("ftp://download.windowsupdate.com/a.cab")]
    [InlineData("http://download.windowsupdate.com:8080/a.cab")]
    [InlineData("http://user@download.windowsupdate.com/a.cab")]
    [InlineData("http://download.windowsupdate.com/a.cab?x=1")]
    [InlineData("http://download.windowsupdate.com/")]
    [InlineData(null)]
    public void ToDownload_RefusesAnyOtherAddress(string? url)
    {
        var update = Assert.Single(Parse(Fixtures.Catalog("sync-huawei-extension.xml"), out _));

        Assert.Throws<SourceException>(() => SyncServiceParser.ToDownload(update with { Files = [update.Files[0] with { Url = url }] }));
    }

    [Fact]
    public void ToDownload_NeedsOneFileWithASha256()
    {
        var update = Assert.Single(Parse(Fixtures.Catalog("sync-huawei-extension.xml"), out _));

        Assert.Throws<SourceException>(() => SyncServiceParser.ToDownload(update with { Files = [] }));
        Assert.Throws<SourceException>(() => SyncServiceParser.ToDownload(update with { Files = [update.Files[0], update.Files[0]] }));
        Assert.Throws<SourceException>(() => SyncServiceParser.ToDownload(update with { Files = [update.Files[0] with { Sha256 = null }] }));
        Assert.Throws<SourceException>(() => SyncServiceParser.ToDownload(update with { Files = [update.Files[0] with { Sha256 = "AAAA" }] }));
    }

    [Fact]
    public void ParseUpdates_OneUnreadableUpdate_LeavesTheOthers()
    {
        // The packed description of the first update is cut off.
        string answer = Fixtures.Catalog("sync-ax210.xml");
        int start = answer.IndexOf("<XmlUpdateBlobCompressed>", StringComparison.Ordinal) + "<XmlUpdateBlobCompressed>".Length;
        int end = answer.IndexOf('<', start);

        var updates = Parse(answer[..(start + 400)] + answer[end..], out var problems);

        Assert.Equal(4, updates.Count);
        Assert.Single(problems);
    }

    [Fact]
    public void ParseUpdates_DescriptionOfAnotherUpdate_IsLeftOut()
    {
        string answer = Fixtures.Catalog("sync-huawei-extension.xml");
        int first = answer.IndexOf(_extension.ToString(), StringComparison.Ordinal);
        string other = answer[..first] + Guid.NewGuid() + answer[(first + 36)..];

        Assert.Empty(Parse(other, out var problems));
        Assert.Contains("description is of", Assert.Single(problems), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<a/>")]
    [InlineData("not xml")]
    [InlineData("<!DOCTYPE a [<!ENTITY x \"y\">]><a>&x;</a>")]
    public void ParseUpdates_NotAnAnswer_Throws(string answer) => Assert.Throws<SourceException>(() => Parse(answer, out _));

    [Fact]
    public void For_OnlyTheIdsOfTheArchitecture()
    {
        var metadata = new DriverMetadata(Guid.NewGuid(), "X", [new DriverMetadata.Driver("1.0", new DateOnly(2026, 1, 1), null, null, null, new Dictionary<string, IReadOnlyList<string>>
        {
            ["amd64"] = [@"PCI\A"],
            ["arm64"] = [@"PCI\A", @"PCI\B"],
        })]);

        Assert.Equal([@"PCI\A"], Assert.Single(metadata.For(_x64)).HardwareIds);

        // Nothing for this PC: all of them with their own architectures, so the ranking can say why.
        var x86 = Assert.Single(metadata.For(new TargetPlatform("x86", 10, 0, 19045)));
        Assert.Equal(["amd64", "arm64"], x86.Architectures);
        Assert.Equal([@"PCI\A", @"PCI\B"], x86.HardwareIds);
    }

    [Fact]
    public void Json_KeepsEverythingAndIsRefusedForAnotherUpdate()
    {
        var saved = Parse(Fixtures.Catalog("sync-ax210.xml"), out _)[0].Metadata;

        var read = DriverMetadata.FromJson(saved.ToJson(), saved.UpdateId);

        Assert.NotNull(read);
        Assert.Equal(saved.ToJson(), read.ToJson());
        Assert.Null(DriverMetadata.FromJson(saved.ToJson(), Guid.NewGuid()));
        Assert.Null(DriverMetadata.FromJson("{", saved.UpdateId));
        Assert.Null(DriverMetadata.FromJson("null", saved.UpdateId));
        string withNull = """{"UpdateId":"ID","Title":"x","Drivers":[{"Version":"1","Date":"2026-01-01","Ids":{"amd64":[null]}}]}""";
        Assert.Null(DriverMetadata.FromJson(withNull.Replace("ID\"", saved.UpdateId + "\"", StringComparison.Ordinal), saved.UpdateId));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10)]
    public void MemoryCabinet_DamagedOrTooLarge_Throws(int limit)
    {
        string answer = Fixtures.Catalog("sync-ax210.xml");
        int start = answer.IndexOf("<XmlUpdateBlobCompressed>", StringComparison.Ordinal) + "<XmlUpdateBlobCompressed>".Length;
        byte[] cabinet = Convert.FromBase64String(answer[start..answer.IndexOf('<', start)]);

        Assert.NotEmpty(MemoryCabinet.Unpack(cabinet, SyncServiceParser.MaxBlobBytes));
        if (limit > 0)
        {
            Assert.Throws<SourceException>(() => MemoryCabinet.Unpack(cabinet, limit));
            return;
        }

        Assert.Throws<SourceException>(() => MemoryCabinet.Unpack([], 1000));
        Assert.Throws<SourceException>(() => MemoryCabinet.Unpack(cabinet[..(cabinet.Length / 2)], SyncServiceParser.MaxBlobBytes));
        byte[] changed = [.. cabinet];
        changed[^40] ^= 0xFF;
        Assert.Throws<SourceException>(() => MemoryCabinet.Unpack(changed, SyncServiceParser.MaxBlobBytes));
    }

    [Fact]
    public async Task Client_AsksForLaterRevisionsOfTheMissingOnesOnly()
    {
        using var service = new FakeSyncService();
        var at200 = service.Add("A (1.0)", "1.0", "2026-01-01", [@"PCI\A"]);
        var at202 = service.Add("B (1.0)", "1.0", "2026-01-01", [@"PCI\B"], revision: 202);
        using var client = new SyncServiceClient(service);

        var (updates, error) = await client.GetAsync([at200, at202], TestContext.Current.CancellationToken);

        Assert.Null(error);
        Assert.Equal([at200, at202], updates.Select(u => u.Metadata.UpdateId));
        Assert.Equal([200, 200, 201, 202], service.Asked.Select(a => a.Revision));
        Assert.Equal([at200], service.Asked[1].Ids);
        Assert.Equal([at202], service.Asked[2].Ids);
        Assert.Equal(1, service.Logins);
    }

    [Fact]
    public async Task Client_UnknownUpdate_IsNoError()
    {
        using var service = new FakeSyncService();
        using var client = new SyncServiceClient(service);

        var (updates, error) = await client.GetAsync([Guid.NewGuid()], TestContext.Current.CancellationToken);

        Assert.Null(error);
        Assert.Empty(updates);
    }

    [Fact]
    public async Task Client_OtherFault_LogsInAgainOnce()
    {
        using var service = new FakeSyncService();
        var id = service.Add("A (1.0)", "1.0", "2026-01-01", [@"PCI\A"]);
        service.Faults.Enqueue("The cookie expired");
        using var client = new SyncServiceClient(service);

        Assert.Single((await client.GetAsync([id], TestContext.Current.CancellationToken)).Updates);
        Assert.Equal(2, service.Logins);

        service.Faults.Enqueue("no");
        service.Faults.Enqueue("still no");
        var (updates, error) = await client.GetAsync([id], TestContext.Current.CancellationToken);
        Assert.Empty(updates);
        Assert.Contains("still no", error?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_ManyUpdates_AreAskedForInParts()
    {
        using var service = new FakeSyncService();
        var ids = Enumerable.Range(0, SyncServiceClient.UpdatesPerRequest + 10).Select(i => service.Add($"A ({i}.0)", $"{i}.0", "2026-01-01", [@"PCI\A"])).ToList();
        using var client = new SyncServiceClient(service);

        var (updates, _) = await client.GetAsync([.. ids, .. ids], TestContext.Current.CancellationToken);

        Assert.Equal(ids.Order(), updates.Select(u => u.Metadata.UpdateId).Order());
        Assert.Equal([10, SyncServiceClient.UpdatesPerRequest], service.Asked.Select(a => a.Ids.Count).Order());
    }

    [Fact]
    public async Task Client_ServiceDown_ReportsItAndTriesTheLoginAgainNextTime()
    {
        using var service = new FakeSyncService { Down = HttpStatusCode.ServiceUnavailable };
        var id = service.Add("A (1.0)", "1.0", "2026-01-01", [@"PCI\A"]);
        using var client = new SyncServiceClient(service);

        Assert.NotNull((await client.GetAsync([id], TestContext.Current.CancellationToken)).Error);

        service.Down = null;
        Assert.Single((await client.GetAsync([id], TestContext.Current.CancellationToken)).Updates);
    }

    [Fact]
    public async Task Client_ManyPartsAtOnce_ShareOneLogin()
    {
        // An XML element belongs to one document; requests built at the same time must not share the login's.
        for (int round = 0; round < 40; round++)
        {
            using var service = new FakeSyncService();
            var ids = Enumerable.Range(0, SyncServiceClient.UpdatesPerRequest * 4).Select(_ => service.Add("A (1.0)", "1.0", "2026-01-01", [@"PCI\A"])).ToList();
            using var client = new SyncServiceClient(service);

            var (updates, error) = await client.GetAsync(ids, TestContext.Current.CancellationToken);

            Assert.Null(error);
            Assert.Equal(ids.Count, updates.Count);
            Assert.Equal(1, service.Logins);
        }
    }

    [Fact]
    public async Task Client_NothingAnswers_IsFoundOutOnce()
    {
        using var service = new FakeSyncService { Unreachable = new HttpRequestException(HttpRequestError.ConnectionError) };
        using var client = new SyncServiceClient(service);

        Assert.NotNull((await client.GetAsync([Guid.NewGuid()], TestContext.Current.CancellationToken)).Error);
        int before = service.Requests;
        Assert.NotNull((await client.GetAsync([Guid.NewGuid()], TestContext.Current.CancellationToken)).Error);

        Assert.Equal(2, before);
        Assert.Equal(before, service.Requests);
    }
}
