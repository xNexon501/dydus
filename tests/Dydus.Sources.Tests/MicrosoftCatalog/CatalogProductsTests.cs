using Dydus.Core.Inf;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class CatalogProductsTests
{
    private static TargetPlatform Windows(int build, string? release = null, int number = 11) =>
        new("amd64", 10, 0, build) { Release = release, WindowsNumber = number };

    // Product strings as they appear on recorded catalog pages (2026-11-29); 26H2 is not used there yet, its name follows the others.
    [Theory]
    [InlineData("Windows 11 Client, version 24H2 and later, Servicing Drivers, Windows 11 Client S, version 24H2 and later, Servicing Drivers", 26100)]
    [InlineData("Windows 11 Client, version 25H2 and later, Servicing Drivers, Windows 11 Client, version 25H2 and later, Upgrade & Servicing Drivers", 26200)]
    [InlineData("Windows 11 Client, version 26H2 and later, Servicing Drivers", 26300)]
    [InlineData("Windows 11 Client, version 22H2 and later, Servicing Drivers", 22621)]
    [InlineData("Windows - Client, version 21H2 and later, Servicing Drivers, Windows - Client S, version 21H2 and later, Servicing Drivers", 22000)]
    [InlineData("Windows 10, Vibranium and later, Servicing Drivers, Windows 10 S, Vibranium and later, Servicing Drivers", 19041)]
    [InlineData("Windows 10, version 1809 and later, Servicing Drivers, Windows 10 S, version 1809 and later, Servicing Drivers", 17763)]
    [InlineData("Windows 11 Client, version 24H2 and later, Servicing Drivers, Windows 10, version 1903 and later, Servicing Drivers", 18362)]
    public void MinBuild_KnownProducts(string products, int expected) =>
        Assert.Equal(expected, CatalogProducts.MinBuild(products, Windows(26300, "26H2")));

    [Theory]
    [InlineData("")]
    [InlineData("Windows 11 Client, version 27H1 and later, Servicing Drivers")]
    [InlineData("Windows 11 Client, version 27H2 and later, Servicing Drivers")]
    [InlineData("Windows 12 Client, version 26H2 and later, Servicing Drivers")]
    [InlineData("Windows Server 2019 and later, Servicing Drivers")]
    [InlineData("Windows 7")]
    [InlineData("Windows 10, version 9999 and later, Servicing Drivers")]
    public void MinBuild_UnknownProducts_IsNull(string products) =>
        Assert.Null(CatalogProducts.MinBuild(products, Windows(26300, "26H2")));

    [Theory]
    [InlineData(31000, "25H2 22H2 Vibranium")]
    [InlineData(26300, "25H2 22H2 Vibranium")]
    [InlineData(26200, "25H2 22H2 Vibranium")]
    [InlineData(26100, "24H2 22H2 Vibranium")]
    [InlineData(22631, "22H2 Vibranium")]
    [InlineData(22000, "21H2 Vibranium")]
    [InlineData(19045, "Vibranium")]
    [InlineData(17763, "1809")]
    [InlineData(14393, "")]
    public void ReleaseWords_NewestReleaseTheBuildHasReached_ThenTheCommonOlderOnes(int build, string expected) =>
        Assert.Equal(expected, string.Join(' ', CatalogProducts.ReleaseWords(Windows(build))));

    [Fact]
    public void MinBuild_Windows10VersionNamesDontMapToWindows11Builds() =>
        // "21H2" means 19044 on Windows 10 but 22000 on Windows 11.
        Assert.Equal(19044, CatalogProducts.MinBuild("Windows 10, version 21H2 and later, Servicing Drivers", Windows(26300)));

    // A Windows that did not exist when this version was made: its own name says which drivers are for it.
    [Theory]
    [InlineData("Windows 11 Client, version 31H2 and later, Servicing Drivers", 31000, "31H2", 11, 31000)]
    [InlineData("Windows 11 Client, version 29H2 and later, Servicing Drivers", 31000, "31H2", 11, 31000)]
    [InlineData("Windows 11 Client, version 32H6 and later, Servicing Drivers", 32600, "32H6", 11, 32600)]
    [InlineData("Windows 12 Client, version 31H2 and later, Servicing Drivers, Windows 12 Client S, version 31H2 and later, Servicing Drivers", 31000, "31H2", 12, 31000)]
    [InlineData("Windows 11 Client, version 24H2 and later, Servicing Drivers", 31000, "31H2", 12, 26100)]
    [InlineData("Windows 11 Client, version 32H2 and later, Servicing Drivers", 31000, "31H2", 11, null)]
    [InlineData("Windows 12 Client, version 31H2 and later, Servicing Drivers", 31000, "31H2", 11, null)]
    [InlineData("Windows 11 Client, version 31H2 and later, Servicing Drivers", 31000, null, 11, null)]
    [InlineData("Windows 10, version 29H2 and later, Servicing Drivers", 31000, "31H2", 11, null)]
    // A first half of a year is a Windows for certain new hardware, no step on the way to the next one.
    [InlineData("Windows 11 Client, version 31H1 and later, Servicing Drivers", 31000, "31H2", 11, null)]
    [InlineData("Windows 11 Client, version 31H1 and later, Servicing Drivers", 30900, "31H1", 11, 30900)]
    [InlineData("Windows 11 Client, version 26H1 and later, Servicing Drivers", 28000, "26H1", 11, 28000)]
    public void MinBuild_ReleaseThisVersionDoesNotKnow(string products, int build, string? release, int number, int? expected) =>
        Assert.Equal(expected, CatalogProducts.MinBuild(products, Windows(build, release, number)));

    [Fact]
    public void MinBuild_26H1_IsNotForThePcsThatGet26H2() =>
        Assert.True(CatalogProducts.MinBuild("Windows 11 Client, version 26H1 and later, Servicing Drivers", Windows(26300, "26H2")) > 26300);

    [Theory]
    [InlineData(31000, "31H2", "31H2")]
    [InlineData(26300, "26H2", "26H2")]
    [InlineData(26200, "25H2", null)]
    [InlineData(31000, null, null)]
    [InlineData(31000, "next", null)]
    public void NewerRelease_OnlyOneThatIsNotAmongTheWords(int build, string? release, string? expected) =>
        Assert.Equal(expected, CatalogProducts.NewerRelease(Windows(build, release)));

    [Theory]
    [InlineData("Windows 13 Home, release 2033 and later, Drivers", true)]
    [InlineData("Windows 11 Client, version 40H2 and later, Servicing Drivers", false)]
    [InlineData("Windows 10 Anniversary Update and Later Servicing Drivers", false)]
    [InlineData("Windows Server 2019 and later, Servicing Drivers", false)]
    [InlineData("Windows 7", false)]
    public void IsUnreadable(string products, bool expected) =>
        Assert.Equal(expected, CatalogProducts.IsUnreadable(products));
}
