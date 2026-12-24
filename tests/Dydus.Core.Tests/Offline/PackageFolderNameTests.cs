using Dydus.Core.Offline;

namespace Dydus.Core.Tests.Offline;

public class PackageFolderNameTests
{
    [Theory]
    [InlineData("Network", "Intel(R) Wi-Fi 6E AX211 160MHz", "packages/3-Network-Intel-Wi-Fi-6E-AX211-160MHz")]
    [InlineData(null, "Realtek High Definition Audio(SST)", "packages/3-Realtek-High-Definition-Audio-SST")]
    [InlineData("Network", "Karta sieciowa Realtek PCIe 2.5GbE Family Controller #2", "packages/3-Network-Karta-sieciowa-Realtek-PCIe")]
    [InlineData(null, "Urz\u0105dzenie d\u017awi\u0119kowe", "packages/3-Urzadzenie-dzwiekowe")]
    [InlineData(null, @"..\..\Windows: a/b?", "packages/3-Windows-a-b")]
    [InlineData(null, "USB 3.", "packages/3-USB-3")]
    [InlineData(null, "Cut in half \ud83d", "packages/3-Cut-in-half")]
    [InlineData(null, "\u8a2d\u5099", "packages/3")]
    [InlineData("Network", "\u8a2d\u5099", "packages/3-Network")]
    [InlineData(null, "", "packages/3")]
    public void For_SaysWhatIsInside(string? kind, string name, string expected)
    {
        string folder = PackageFolderName.For("packages", 3, kind, name, ["driver.inf"]);

        Assert.Equal(expected, folder);
        Assert.True(OfflineManifestSerializer.IsSafePackageFile(folder, "driver.inf"));
        Assert.Equal(3, PackageFolderName.NumberOf(folder));
    }

    /// <summary>A package that fits under "packages/3" must fit under its new name too.</summary>
    [Theory]
    [InlineData(150)]
    [InlineData(170)]
    [InlineData(180)]
    [InlineData(189)]
    public void For_ALongFilePath_ShortensTheNameNotThePackage(int length)
    {
        string file = new string('a', length - 4) + ".sys";

        string folder = PackageFolderName.For("packages", 3, "Network", "Intel(R) Wi-Fi 6E AX211 160MHz", ["driver.inf", file]);

        Assert.True(OfflineManifestSerializer.IsSafePackageFile(folder, file), folder);
        Assert.StartsWith("packages/3", folder, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("packages/12", 12)]
    [InlineData("packages/12-Network", 12)]
    [InlineData("12-3", 12)]
    [InlineData("packages/other", 0)]
    [InlineData("packages/-1", 0)]
    public void NumberOf_ReadsOldAndNewNames(string folder, int expected) => Assert.Equal(expected, PackageFolderName.NumberOf(folder));
}
