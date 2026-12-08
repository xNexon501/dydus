using Dydus.Sources.Chipset;

namespace Dydus.Sources.Tests.Chipset;

/// <summary>AMD's chipset support page, recorded 2026-12-08 (<c>tests/fixtures/amd/chipset-x870e.html</c>, driver list only).</summary>
public sealed class AmdChipsetPageTests
{
    private const string Link = "https://drivers.amd.com/drivers/amd_chipset_software_8.11.26.148.exe";

    private static string Page => Fixtures.Oem("amd", "chipset-x870e.html");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Parse_RecordedPage_GivesThePackage(bool windows11)
    {
        var release = AmdChipsetPage.Parse(Page, windows11);

        Assert.Equal(new Version(8, 11, 26, 148), release.Revision);
        Assert.Equal(new DateOnly(2026, 12, 3), release.Date);
        Assert.Equal(new Uri(Link), release.Url);
        Assert.Equal("amd_chipset_software_8.11.26.148.exe", release.FileName);
    }

    [Fact]
    public void Parse_TheOtherWindowsSectionIsNotRead()
    {
        // Only the Windows 10 entry is changed, so Windows 11 must still read its own.
        int win10 = Page.IndexOf("Windows 10 - 64-Bit Edition", StringComparison.Ordinal);
        string page = Page[..win10] + Page[win10..].Replace("8.11.26.148", "8.11.26.100", StringComparison.Ordinal);

        Assert.Equal(new Version(8, 11, 26, 148), AmdChipsetPage.Parse(page, windows11: true).Revision);
        Assert.Equal(new Version(8, 11, 26, 100), AmdChipsetPage.Parse(page, windows11: false).Revision);
    }

    [Theory]
    [InlineData("https://drivers.amd.com/drivers/amd_chipset_software_8.11.26.147.exe")]
    [InlineData("http://drivers.amd.com/drivers/amd_chipset_software_8.11.26.148.exe")]
    [InlineData("https://drivers.amd.com.evil.example/drivers/amd_chipset_software_8.11.26.148.exe")]
    [InlineData("https://drivers.amd.com/drivers/other.exe")]
    public void Parse_LinkNotThePackageOfTheRevision_IsRefused(string link)
    {
        Assert.Throws<SourceException>(() => AmdChipsetPage.Parse(Page.Replace(Link, link, StringComparison.Ordinal), windows11: true));
    }

    [Theory]
    [InlineData("<p>8.11.26.148</p>", "<p>8.11.26</p>")]
    [InlineData("<p>8.11.26.148</p>", "<p>8.11.26.148 beta</p>")]
    [InlineData("2026-12-03", "12/03/2026")]
    [InlineData("<h4>AMD Chipset Drivers</h4>", "<h4>AMD Chipset Software</h4>")]
    [InlineData("Windows 11 - 64-Bit Edition", "Windows 11")]
    public void Parse_LayoutChange_IsRefused(string from, string to)
    {
        Assert.Throws<SourceException>(() => AmdChipsetPage.Parse(Page.Replace(from, to, StringComparison.Ordinal), windows11: true));
    }

    [Fact]
    public void Parse_ChipsetEntryTwiceInTheSection_IsRefused()
    {
        int start = Page.IndexOf("<article", StringComparison.Ordinal);
        int end = Page.IndexOf("</article>", start, StringComparison.Ordinal) + "</article>".Length;
        string page = Page.Insert(end, Page[start..end]);

        var ex = Assert.Throws<SourceException>(() => AmdChipsetPage.Parse(page, windows11: true));
        Assert.Contains("2 chipset packages", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_TooLarge_IsRefused()
    {
        Assert.Throws<SourceException>(() => AmdChipsetPage.Parse(new string(' ', AmdChipsetPage.MaxPageBytes + 1), windows11: true));
    }
}
