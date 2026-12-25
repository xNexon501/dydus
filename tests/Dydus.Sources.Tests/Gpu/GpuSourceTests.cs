using System.Net;
using System.Text;
using Dydus.Core.Gpu;
using Dydus.Sources.Gpu;

namespace Dydus.Sources.Tests.Gpu;

public class GpuSourceTests
{
    // RX 6800 XT on the dev PC (RDNA2), and an RTX 4070 desktop.
    private static readonly PciDeviceId _rx6800Xt = new(0x1002, 0x73BF, 0x5201, 0x1849, 0xC1);
    private static readonly PciDeviceId _rtx4070 = new(0x10DE, 0x2786, null, null, 0xA1);

    private static readonly IReadOnlySet<string> _hosts =
        new HashSet<string>(["a.example", "b.example"], StringComparer.OrdinalIgnoreCase);

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Redirect(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.MovedPermanently);
        response.Headers.Location = new Uri(location);
        return response;
    }

    /// <summary>AMD as seen 2026-11-29: www2.ati.com redirects to the same path on drivers.amd.com.</summary>
    private static FakeHandler AmdServer() => new(uri =>
        uri.Host == "www2.ati.com"
            ? Redirect("https://drivers.amd.com" + uri.AbsolutePath)
            : Json(GpuSourceFixtures.Amd(Path.GetFileName(uri.AbsolutePath))));

    [Fact]
    public async Task Amd_Rdna2_GetsTheMaintenancePackage_AfterFollowingTheRedirect()
    {
        var handler = AmdServer();
        using var source = new AmdSource(handler);

        var offer = await source.FindOfferAsync(_rx6800Xt, GpuChannel.Recommended, TestContext.Current.CancellationToken);

        Assert.NotNull(offer);
        Assert.Equal("26.11.2", offer.Version);
        Assert.StartsWith("25.10.45.29-", offer.InternalBuild, StringComparison.Ordinal);
        Assert.Equal(
            [
                "https://drivers.amd.com/drivers/installer/json/version.json",
                "https://www2.ati.com/drivers/installer/json/DrvDldDetails_Consumer_WHQL_Win11_p.json",
                "https://drivers.amd.com/drivers/installer/json/DrvDldDetails_Consumer_WHQL_Win11_p.json",
                "https://www2.ati.com/drivers/installer/json/DrvDldDetails_Consumer_RDNA1_RDNA2_Win11.json",
                "https://drivers.amd.com/drivers/installer/json/DrvDldDetails_Consumer_RDNA1_RDNA2_Win11.json",
            ],
            handler.Requests.Select(u => u.AbsoluteUri));
    }

    [Fact]
    public async Task Amd_SecondLookup_ComesFromTheCache()
    {
        var handler = AmdServer();
        using var source = new AmdSource(handler);
        var ct = TestContext.Current.CancellationToken;

        await source.FindOfferAsync(_rx6800Xt, GpuChannel.Recommended, ct);
        int sent = handler.Requests.Count;
        var again = await source.FindOfferAsync(_rx6800Xt, GpuChannel.Recommended, ct);

        Assert.NotNull(again);
        Assert.Equal(sent, handler.Requests.Count);
    }

    [Fact]
    public async Task Amd_UnknownGpu_GetsNoOffer()
    {
        using var source = new AmdSource(AmdServer());

        var offer = await source.FindOfferAsync(new PciDeviceId(0x1002, 0xFFFF, null, null, 0x00), GpuChannel.Recommended, TestContext.Current.CancellationToken);

        Assert.Null(offer);
    }

    [Fact]
    public async Task Amd_BranchThatIsGone_IsAnErrorOnlyForACardTheOthersDontName()
    {
        // As if AMD had renamed the branch of its older cards.
        var server = new FakeHandler(uri =>
            uri.Host == "www2.ati.com" ? Redirect("https://drivers.amd.com" + uri.AbsolutePath)
            : Json(GpuSourceFixtures.Amd(Path.GetFileName(uri.AbsolutePath)).Replace("\"Consumer_Maintenance_Win10\"", "\"Consumer_Renamed\"", StringComparison.Ordinal)));
        using var source = new AmdSource(server);
        var ct = TestContext.Current.CancellationToken;

        var error = await Assert.ThrowsAsync<SourceException>(() => source.FindOfferAsync(_rx6800Xt, GpuChannel.Recommended, ct));

        Assert.Contains("Consumer_Maintenance_Win10", error.Message, StringComparison.Ordinal);
        Assert.Equal(SourceProblem.Unreadable, SourceProblems.Of(error));
        Assert.NotNull(await source.FindOfferAsync(new PciDeviceId(0x1002, 0x7550, null, null, 0xC0), GpuChannel.Recommended, ct));
    }

    [Fact]
    public async Task Amd_RedirectOffTheAllowlist_IsRefused()
    {
        var handler = new FakeHandler(uri => uri.AbsolutePath.EndsWith("version.json", StringComparison.Ordinal)
            ? Json(GpuSourceFixtures.Amd("version.json"))
            : Redirect("https://evil.example" + uri.AbsolutePath));
        using var source = new AmdSource(handler);

        await Assert.ThrowsAsync<SourceException>(() =>
            source.FindOfferAsync(_rx6800Xt, GpuChannel.Recommended, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(handler.Requests, u => u.Host == "evil.example");
    }

    [Fact]
    public async Task Amd_RefusesAnNvidiaGpu()
    {
        using var source = new AmdSource(AmdServer());

        await Assert.ThrowsAsync<ArgumentException>(() =>
            source.FindOfferAsync(_rtx4070, GpuChannel.Recommended, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Nvidia_Offer()
    {
        var handler = NvidiaServer(() => FileHeaders(1_035_605_192));
        using var source = new NvidiaSource(26100, laptop: false, handler);

        var offer = await source.FindOfferAsync(_rtx4070, GpuChannel.GameReady, TestContext.Current.CancellationToken);

        Assert.Equal("621.40", offer?.Version);
        Assert.Equal(1_035_605_192, offer?.SizeBytes);
        Assert.Equal([NvidiaLookup.LookupHost, NvidiaLookup.DownloadHost], handler.Requests.Select(r => r.Host));

        // The installer itself is never fetched by a check.
        Assert.Equal([HttpMethod.Get, HttpMethod.Head], handler.Sent.Select(r => r.Method));
    }

    [Fact]
    public async Task Nvidia_NoAnswerAboutTheSize_StillOffersTheDriver()
    {
        Func<HttpResponseMessage>[] answers =
        [
            () => throw new HttpRequestException("reset"),
            () => new HttpResponseMessage(HttpStatusCode.Forbidden),
            () => Redirect("https://evil.example/x.exe"),
            () => FileHeaders(0),
        ];
        foreach (var answer in answers)
        {
            var handler = NvidiaServer(answer);
            using var source = new NvidiaSource(26100, laptop: false, handler);

            var offer = await source.FindOfferAsync(_rtx4070, GpuChannel.GameReady, TestContext.Current.CancellationToken);

            Assert.Equal("621.40", offer?.Version);
            Assert.Null(offer?.SizeBytes);
            Assert.Equal(2, handler.Requests.Count);
        }
    }

    /// <summary>The recorded lookup answer, and <paramref name="file"/> for the installer's URL.</summary>
    private static FakeHandler NvidiaServer(Func<HttpResponseMessage> file) => new(uri =>
        uri.Host == NvidiaLookup.DownloadHost ? file() : Json(GpuSourceFixtures.Nvidia("lookup-2786-desktop-gameready.json")));

    private static HttpResponseMessage FileHeaders(long size)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        response.Content.Headers.ContentLength = size;
        return response;
    }

    [Fact]
    public async Task Nvidia_UnknownGpu_404WithJson_IsNoOffer()
    {
        // Live 2026-11-30: an unknown device ID gets HTTP 404 with this JSON body.
        var handler = new FakeHandler(_ => Json(GpuSourceFixtures.Nvidia("lookup-ffff-unknown.json"), HttpStatusCode.NotFound));
        using var source = new NvidiaSource(26100, laptop: false, handler);

        var offer = await source.FindOfferAsync(new PciDeviceId(0x10DE, 0xFFFF, null, null, null), GpuChannel.GameReady, TestContext.Current.CancellationToken);

        Assert.Null(offer);
    }

    [Fact]
    public async Task Nvidia_404WithAnHtmlPage_IsASourceError()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>Not Found</html>") });
        using var source = new NvidiaSource(26100, laptop: false, handler);

        await Assert.ThrowsAsync<SourceException>(() =>
            source.FindOfferAsync(_rtx4070, GpuChannel.GameReady, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Client_404_IsAnErrorUnlessAsked()
    {
        using var client = new VendorHttpClient("Test", _hosts, 1024, new FakeHandler(_ => Json("{}", HttpStatusCode.NotFound)));

        await Assert.ThrowsAsync<SourceException>(() =>
            client.GetAsync(new Uri("https://a.example/x"), s => s, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("http://a.example/x")]
    [InlineData("https://a.example:8443/x")]
    [InlineData("https://c.example/x")]
    public async Task Client_RefusesUrlsOffTheAllowlist_WithoutSending(string url)
    {
        var handler = new FakeHandler(_ => Json("{}"));
        using var client = new VendorHttpClient("Test", _hosts, 1024, handler);

        await Assert.ThrowsAsync<SourceException>(() => client.GetAsync(new Uri(url), s => s, TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Client_FollowsAllowlistedRedirects()
    {
        var handler = new FakeHandler(uri => uri.Host == "a.example" ? Redirect("https://b.example/y") : Json("ok"));
        using var client = new VendorHttpClient("Test", _hosts, 1024, handler);

        string body = await client.GetAsync(new Uri("https://a.example/x"), s => s, TestContext.Current.CancellationToken);

        Assert.Equal("ok", body);
    }

    [Fact]
    public async Task Client_RefusesARedirectToHttp()
    {
        var handler = new FakeHandler(uri => uri.Host == "a.example" ? Redirect("http://b.example/y") : Json("ok"));
        using var client = new VendorHttpClient("Test", _hosts, 1024, handler);

        await Assert.ThrowsAsync<SourceException>(() =>
            client.GetAsync(new Uri("https://a.example/x"), s => s, TestContext.Current.CancellationToken));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Client_StopsARedirectLoop()
    {
        var handler = new FakeHandler(_ => Redirect("https://a.example/x"));
        using var client = new VendorHttpClient("Test", _hosts, 1024, handler);

        await Assert.ThrowsAsync<SourceException>(() =>
            client.GetAsync(new Uri("https://a.example/x"), s => s, TestContext.Current.CancellationToken));
        Assert.Equal(VendorHttpClient.MaxRedirects + 1, handler.Requests.Count);
    }

    [Fact]
    public async Task Client_RefusesATooLargeBody()
    {
        using var client = new VendorHttpClient("Test", _hosts, 16, new FakeHandler(_ => Json(new string('x', 17))));

        await Assert.ThrowsAsync<SourceException>(() =>
            client.GetAsync(new Uri("https://a.example/x"), s => s, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Client_RetriesOnceOnANetworkError()
    {
        int calls = 0;
        var handler = new FakeHandler(_ => ++calls == 1 ? throw new HttpRequestException("reset") : Json("ok"));
        using var client = new VendorHttpClient("Test", _hosts, 1024, handler);

        string body = await client.GetAsync(new Uri("https://a.example/x"), s => s, TestContext.Current.CancellationToken);

        Assert.Equal("ok", body);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Client_DoesNotCacheAnAnswerThatFailedToParse()
    {
        var handler = new FakeHandler(_ => Json("bad"));
        using var client = new VendorHttpClient("Test", _hosts, 1024, handler);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<SourceException>(() => client.GetAsync<string>(new Uri("https://a.example/x"), _ => throw new SourceException("bad"), ct));
        string body = await client.GetAsync(new Uri("https://a.example/x"), s => s, ct);

        Assert.Equal("bad", body);
        Assert.Equal(2, handler.Requests.Count);
    }
}
