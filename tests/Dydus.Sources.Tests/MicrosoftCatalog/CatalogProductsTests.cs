using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class CatalogProductsTests
{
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
        Assert.Equal(expected, CatalogProducts.MinBuild(products));

    [Theory]
    [InlineData("")]
    [InlineData("Windows 11 Client, version 26H1 and later, Servicing Drivers")]
    [InlineData("Windows Server 2019 and later, Servicing Drivers")]
    [InlineData("Windows 7")]
    [InlineData("Windows 10, version 9999 and later, Servicing Drivers")]
    public void MinBuild_UnknownProducts_IsNull(string products) =>
        Assert.Null(CatalogProducts.MinBuild(products));

    [Theory]
    [InlineData(28000, "25H2 22H2 Vibranium")]
    [InlineData(26300, "25H2 22H2 Vibranium")]
    [InlineData(26200, "25H2 22H2 Vibranium")]
    [InlineData(26100, "24H2 22H2 Vibranium")]
    [InlineData(22631, "22H2 Vibranium")]
    [InlineData(22000, "21H2 Vibranium")]
    [InlineData(19045, "Vibranium")]
    [InlineData(17763, "1809")]
    [InlineData(14393, "")]
    public void ReleaseWords_NewestReleaseTheBuildHasReached_ThenTheCommonOlderOnes(int build, string expected) =>
        Assert.Equal(expected, string.Join(' ', CatalogProducts.ReleaseWords(build)));

    [Fact]
    public void MinBuild_Windows10VersionNamesDontMapToWindows11Builds() =>
        // "21H2" means 19044 on Windows 10 but 22000 on Windows 11.
        Assert.Equal(19044, CatalogProducts.MinBuild("Windows 10, version 21H2 and later, Servicing Drivers"));
}
