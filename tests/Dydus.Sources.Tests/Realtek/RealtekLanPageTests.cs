using Dydus.Core.Drivers;
using Dydus.Sources.Realtek;

namespace Dydus.Sources.Tests.Realtek;

/// <summary>Realtek's PCIe LAN download page, recorded 2026-12-09 (<c>tests/fixtures/realtek/lan-pcie.html</c>, download tables only).</summary>
public sealed class RealtekLanPageTests
{
    private const string Ndis = "<td>Win10/Win11 Auto Installation Program (NDIS)</td>";
    private const string Cx = "<td>Win11 Auto Installation Program (NetAdapterCx)</td>";

    private static string Page => Fixtures.Oem("realtek", "lan-pcie.html");

    [Fact]
    public void Parse_RecordedPage_GivesBothFamilies_WithAndWithoutPowerSaving()
    {
        var releases = RealtekLanPage.Parse(Page);

        Assert.Equal(
            [
                new RealtekLanRelease(RealtekLanFamily.Ndis, "10.80.50", 80, new DateOnly(2026, 10, 5)),
                new RealtekLanRelease(RealtekLanFamily.NetAdapterCx, "11.031.50", 31, new DateOnly(2026, 10, 5)),
                new RealtekLanRelease(RealtekLanFamily.Ndis, "10.80.20", 80, new DateOnly(2026, 10, 5), PowerSaving: false),
                new RealtekLanRelease(RealtekLanFamily.NetAdapterCx, "11.031.20", 31, new DateOnly(2026, 10, 5), PowerSaving: false),
            ],
            releases);
    }

    [Fact]
    public void Parse_NoPowerSavingRows_AreKeptApart()
    {
        string page = Page.Replace("<td>10.80.20</td>", "<td>10.99.20</td>", StringComparison.Ordinal)
            .Replace("<td>11.031.20</td>", "<td>11.099.20</td>", StringComparison.Ordinal);

        Assert.Equal([80, 31], RealtekLanPage.Parse(page).Where(r => r.PowerSaving).Select(r => r.Line));
        Assert.Equal([99, 99], RealtekLanPage.Parse(page).Where(r => !r.PowerSaving).Select(r => r.Line));
    }

    [Theory]
    [InlineData(" - Not Support Power Saving</td>", " - Something else</td>")]
    [InlineData(".20</td>", ".20a</td>")]
    [InlineData(" - Not Support Power Saving</td>", " - Not Support Power Saving</td><td>x</td>")]
    public void Parse_OddOrMissingNoPowerSavingRows_StillGiveTheOthers(string from, string to)
    {
        string page = Page.Replace(from, to, StringComparison.Ordinal);

        Assert.Equal(["10.80.50", "11.031.50"], RealtekLanPage.Parse(page).Select(r => r.PackageVersion));
    }

    [Fact]
    public void RowName_IsTheRowsTextOnThePage()
    {
        foreach (var release in RealtekLanPage.Parse(Page))
        {
            Assert.Contains($"<td>{RealtekLanPage.RowName(release)}</td>", Page, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Parse_RowOutsideTheWindowsSection_IsNotRead()
    {
        // The same description under the DOS section doesn't count as a second row.
        int dos = Page.IndexOf("<h2 class=\"title\">DOS</h2>", StringComparison.Ordinal);
        string page = Page.Insert(dos + 30, $"<table><tr>{Ndis}<td>10.99.50</td><td>2026/12/01</td><td>5 MB</td></tr></table>");

        Assert.Equal(80, RealtekLanPage.Parse(page)[0].Line);
    }

    [Theory]
    [InlineData("<td>10.80.50</td>", "<td>10.80</td>")]
    [InlineData("<td>10.80.50</td>", "<td>11.031.50</td>")]
    [InlineData("<td>11.031.50</td>", "<td>11.31.50</td>")]
    [InlineData("<td>11.031.50</td>", "<td>1168.31.1003.2026</td>")]
    [InlineData(Ndis, "<td>Win10/Win11 Auto Installation Program</td>")]
    [InlineData(Cx, "<td>Win11 Auto Installation Program (NetAdapterCx) </td><td>x</td>")]
    [InlineData("<h2 class=\"title\">Windows</h2>", "<h2 class=\"title\">Microsoft Windows</h2>")]
    public void Parse_LayoutChange_IsRefused(string from, string to)
    {
        Assert.Throws<SourceException>(() => RealtekLanPage.Parse(Page.Replace(from, to, StringComparison.Ordinal)));
    }

    [Fact]
    public void Parse_UnexpectedDate_IsRefused()
    {
        int row = Page.IndexOf(Ndis, StringComparison.Ordinal);
        string page = Page[..row] + Page[row..].Replace("2026/10/05", "05.10.2026", StringComparison.Ordinal);

        Assert.Throws<SourceException>(() => RealtekLanPage.Parse(page));
    }

    [Fact]
    public void Parse_RowTwice_IsRefused()
    {
        int row = Page.IndexOf(Ndis, StringComparison.Ordinal);
        string page = Page.Insert(row, $"{Ndis}<td>10.81.50</td><td>2026/11/01</td><td>5 MB</td></tr><tr>");

        Assert.Throws<SourceException>(() => RealtekLanPage.Parse(page));
    }

    [Fact]
    public async Task FetchAsync_ReadsOnlyThePage()
    {
        var handler = new FakeHandler(_ => FakeHandler.Html(Page));

        var releases = await RealtekLanPage.FetchAsync(handler, cache: null, log: null, TestContext.Current.CancellationToken);

        Assert.Equal(4, releases.Count);
        Assert.Equal([RealtekLanPage.PageUri], handler.Requests);
    }

    [Fact]
    public async Task FetchAsync_AsksOnceADay_AndAgainWhenTheKeptPageIsNoUse()
    {
        string folder = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ResponseCache(folder, TimeSpan.FromHours(1));
            var handler = new FakeHandler(_ => FakeHandler.Html(Page));
            Task<IReadOnlyList<RealtekLanRelease>> Fetch(ResponseCache from) => RealtekLanPage.FetchAsync(handler, from, log: null, TestContext.Current.CancellationToken);

            var first = await Fetch(cache);
            Assert.Equal(first, await Fetch(cache));
            Assert.Single(handler.Requests);

            cache.Set(RealtekLanPage.PageUri.AbsoluteUri, "<html>something else</html>");
            Assert.Equal(first, await Fetch(cache));
            Assert.Equal(2, handler.Requests.Count);

            Assert.Equal(first, await Fetch(new ResponseCache(folder, TimeSpan.Zero)));
            Assert.Equal(3, handler.Requests.Count);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public async Task FetchAsync_KeepsNoPageItCanNotRead()
    {
        string folder = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        var handler = new FakeHandler(_ => FakeHandler.Html("<html>busy</html>"));

        await Assert.ThrowsAsync<SourceException>(() => RealtekLanPage.FetchAsync(handler, new ResponseCache(folder, TimeSpan.FromHours(1)), log: null, TestContext.Current.CancellationToken));

        Assert.False(Directory.Exists(folder));
    }
}
