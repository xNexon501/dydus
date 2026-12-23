using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class CatalogParserTests
{
    [Fact]
    public void ParseSearch_RecordedAx210Page()
    {
        var rows = CatalogParser.ParseSearch(Fixtures.SearchAx210);

        Assert.Equal(25, rows.Count);
        Assert.Equal(25, rows.Select(r => r.UpdateId).Distinct().Count());

        var first = rows[0];
        Assert.Equal(Guid.Parse(Fixtures.Ax210UpdateId), first.UpdateId);
        Assert.Equal("Intel net Driver Update (24.40.0.4)", first.Title);
        Assert.Equal("24.40.0.4", first.Version);
        Assert.Equal(new DateOnly(2026, 4, 12), first.LastUpdated);
        Assert.Equal("Drivers (Networking)", first.Classification);
        Assert.StartsWith("Windows 11 Client, version 24H2 and later, Servicing Drivers", first.Products, StringComparison.Ordinal);
        Assert.Equal(24467933, first.SizeBytes);
    }

    [Fact]
    public void ParseSearchPage_SaysWhenTheCatalogLeftMatchesOut()
    {
        var page = CatalogParser.ParseSearchPage(Fixtures.SearchAx210);

        Assert.Equal(1000, page.Total);
        Assert.True(page.IsCut);
        Assert.False((page with { Total = 999 }).IsCut);

        // A page that no longer names the number: asked again rather than trusted.
        Assert.True((page with { Total = null }).IsCut);
        Assert.False(CatalogParser.ParseSearchPage(Fixtures.SearchNoResults).IsCut);
    }

    [Fact]
    public void ParseSearch_RowsAreSortedNewestFirst()
    {
        var dates = CatalogParser.ParseSearch(Fixtures.SearchAx210).Select(r => r.LastUpdated!.Value).ToList();

        Assert.Equal(dates.OrderByDescending(d => d), dates);
    }

    [Fact]
    public void ParseSearch_NoResultsPage_IsEmpty() =>
        Assert.Empty(CatalogParser.ParseSearch(Fixtures.SearchNoResults));

    [Fact]
    public void ParseSearch_BusyPage_ThrowsInsteadOfReportingNoResults() =>
        // Recorded while rate-limited: an empty results container and no "no results" note.
        Assert.Throws<SourceException>(() => CatalogParser.ParseSearch(Fixtures.SearchBusy));

    [Fact]
    public void IsBusyPage_OnlyForTheBusyPage()
    {
        Assert.True(CatalogParser.IsBusyPage(Fixtures.SearchBusy));
        Assert.False(CatalogParser.IsBusyPage(Fixtures.SearchNoResults));
        Assert.False(CatalogParser.IsBusyPage(Fixtures.SearchAx210));
        Assert.False(CatalogParser.IsBusyPage(Fixtures.DetailsAx210));
    }

    [Theory]
    [InlineData("<html><body>Something went wrong</body></html>")]
    [InlineData("<table id=\"ctl00_catalogBody_updateMatches\"></table>")]
    public void ParseSearch_UnexpectedPage_Throws(string html) =>
        Assert.Throws<SourceException>(() => CatalogParser.ParseSearch(html));

    [Fact]
    public void ParseDetails_RecordedAx210Page()
    {
        var details = CatalogParser.ParseDetails(Fixtures.DetailsAx210, Guid.Parse(Fixtures.Ax210UpdateId));

        Assert.Equal("Intel net Driver Update (24.40.0.4)", details.Title);
        Assert.Equal("24.40.0.4", details.Version);
        Assert.Equal(new DateOnly(2026, 4, 13), details.Date);
        Assert.Equal("Intel", details.Provider);
        Assert.Equal("Intel Corporation", details.Manufacturer);
        Assert.Equal("Networking", details.DriverClass);
        Assert.Equal(["amd64"], details.Architectures);
        Assert.Contains(Fixtures.Ax210Subsys, details.HardwareIds, StringComparer.OrdinalIgnoreCase);
        Assert.True(details.HardwareIds.Count > 100);

        // The list holds hardware IDs only: the "Supported Update IDs" box after it must not leak in.
        Assert.All(details.HardwareIds, id => Assert.StartsWith("pci\\", id, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ParseDetails_WrongUpdateId_Throws() =>
        Assert.Throws<SourceException>(() => CatalogParser.ParseDetails(Fixtures.DetailsAx210, Guid.NewGuid()));

    [Fact]
    public void ParseDetails_PageWithoutHardwareIds_Throws()
    {
        string html = """
            <span id="ScopedViewHandler_titleText">X</span>
            <span id="ScopedViewHandler_version">1.0.0.0</span>
            <span id="ScopedViewHandler_versionDate">1/2/2026</span>
            """;

        Assert.Throws<SourceException>(() => CatalogParser.ParseDetails(html, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("4/13/2026", 2026, 4, 13)]
    [InlineData("12/1/2025", 2025, 12, 1)]
    public void ParseDate_UsFormat(string text, int y, int m, int d) =>
        Assert.Equal(new DateOnly(y, m, d), CatalogParser.ParseDate(text));

    [Fact]
    public void ParseDate_Invalid_IsNull() => Assert.Null(CatalogParser.ParseDate("13/13/2026"));
}
