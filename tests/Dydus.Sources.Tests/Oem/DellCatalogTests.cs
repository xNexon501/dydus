using System.Text;
using Dydus.Core.Drivers;
using Dydus.Core.Inf;
using Dydus.Sources.Oem;

namespace Dydus.Sources.Tests.Oem;

public class DellCatalogTests
{
    private const string XpsSystemId = "0C87";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26100);

    private static MemoryStream Utf8(string text) => new(Encoding.UTF8.GetBytes(text));

    private static string Index => Fixtures.Oem("dell", "catalog-index-pc.xml");

    private static string Xps => Fixtures.Oem("dell", "xps13-9340-0C87.xml");

    private static IReadOnlyList<DriverCandidate> XpsCandidates(TargetPlatform? platform = null, string? xml = null) =>
        DellCatalog.Candidates(Utf8(xml ?? Xps), XpsSystemId, platform ?? _win11);

    [Fact]
    public void FindPlatform_ReturnsTheModelsCatalogWithItsHash()
    {
        var found = DellCatalog.FindPlatform(Utf8(Index), "0c87");

        Assert.NotNull(found);
        Assert.Equal("XPS 13 9340", found.Model);
        Assert.Equal("https://downloads.dell.com/FOLDER15293948M/1/XPS_Notebook_0C87.cab", found.Download.Url.AbsoluteUri);
        Assert.Equal("XPS_Notebook_0C87.cab", found.Download.FileName);
        Assert.Equal("F5643907E2577A1F52642EF92F3ED822F96BDDEA53803D33DCC49980C6BB537D", Convert.ToHexString(found.Download.Sha256!));
    }

    [Fact]
    public void FindPlatform_UnknownSystem_IsNull()
    {
        Assert.Null(DellCatalog.FindPlatform(Utf8(Index), "FFFF"));
    }

    [Fact]
    public void FindPlatform_ReadsTheUtf16FileDellServes()
    {
        string utf16 = Index.Replace("encoding=\"utf-8\"", "encoding=\"utf-16\"", StringComparison.Ordinal);
        using var stream = new MemoryStream(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(utf16)).ToArray());

        Assert.NotNull(DellCatalog.FindPlatform(stream, XpsSystemId));
    }

    [Fact]
    public void FindPlatform_RefusesAnotherDownloadHost()
    {
        string xml = Index.Replace("baseLocation=\"downloads.dell.com\"", "baseLocation=\"downloads.example.com\"", StringComparison.Ordinal);

        Assert.Throws<SourceException>(() => DellCatalog.FindPlatform(Utf8(xml), XpsSystemId));
    }

    [Fact]
    public void FindPlatform_RefusesADtd()
    {
        string xml = Index.Replace("<ManifestIndex ", "<!DOCTYPE x [<!ENTITY e \"x\">]><ManifestIndex ", StringComparison.Ordinal);

        Assert.Throws<SourceException>(() => DellCatalog.FindPlatform(Utf8(xml), XpsSystemId));
    }

    [Fact]
    public void Candidates_OneCandidatePerDeviceWithTheInfVersion()
    {
        var goodix = XpsCandidates().Where(c => c.Id == "HRXRJ").ToList();

        // The DriverVer lines of the four INFs in the package are 3.4.310.310, 3.4.340.310, 3.4.380.310 and 3.4.38.260.
        Assert.Equal(4, goodix.Count);
        var first = goodix[0];
        Assert.Equal(["USB\\VID_27C6&PID_6304"], first.HardwareIds);
        Assert.Equal(DriverVersion.ParseOrNull("3.4.310.310"), first.Version);
        Assert.Equal("Dell", first.Source);
        Assert.Equal("Goodix Fingerprint Sensor Driver", first.Title);
        Assert.Equal("Security", first.Class);
        Assert.Equal(new DateOnly(2024, 2, 19), first.Date);
        Assert.Equal(["amd64"], first.Architectures);
        Assert.Equal(22000, first.MinOsBuild);
        Assert.Equal(26601256, first.SizeBytes);
        Assert.Equal("https://downloads.dell.com/FOLDER10862629M/1/Goodix-Fingerprint-Sensor-Driver_HRXRJ_WIN64_4.10.3.310_A00.EXE", first.Download!.Url.AbsoluteUri);
        Assert.Equal("03F211EBE6631AE3E85A60C2D6F49F4D647A56D202E2F8E1DF5BAD6C91021229", Convert.ToHexString(first.Download.Sha256!));
        Assert.Equal(["3.4.310.310", "3.4.340.310", "3.4.380.310", "3.4.38.260"], goodix.Select(c => c.Version.ToString()));
    }

    [Fact]
    public void Candidates_OnlyDriverPackagesWithoutGraphics()
    {
        // The fixture also has an application (W1RMW), dock firmware (0VGV6), a BIOS (D8XNH) and the Intel graphics
        // driver (N1RJR, Video category).
        Assert.Equal(["7366F", "DHPVC", "FH0FP", "HRXRJ"], XpsCandidates().Select(c => c.Id).Distinct().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Candidates_PciInfoBecomesAWindowsHardwareId()
    {
        var serialIo = XpsCandidates().Where(c => c.Id == "DHPVC").SelectMany(c => c.HardwareIds).ToList();

        // Dell leaves subDeviceID/subVendorID empty here: the ID has no SUBSYS part then.
        Assert.Contains("PCI\\VEN_8086&DEV_7F79", serialIo);
        Assert.DoesNotContain(serialIo, id => id.Contains("SUBSYS_&", StringComparison.Ordinal) || id.EndsWith("SUBSYS_", StringComparison.Ordinal));
    }

    [Fact]
    public void Candidates_SubsystemIsAppendedWhenGiven()
    {
        string xml = Xps.Replace(
            "<PCIInfo deviceID=\"7F79\" vendorID=\"8086\" subDeviceID=\"\" subVendorID=\"\" />",
            "<PCIInfo deviceID=\"7F79\" vendorID=\"8086\" subDeviceID=\"0c87\" subVendorID=\"1028\" />",
            StringComparison.Ordinal);

        Assert.Contains(XpsCandidates(xml: xml).SelectMany(c => c.HardwareIds), id => id == "PCI\\VEN_8086&DEV_7F79&SUBSYS_0C871028");
    }

    [Fact]
    public void Candidates_Windows10_UsesTheWindows10Codes()
    {
        var win10 = XpsCandidates(new TargetPlatform("amd64", 10, 0, 19045));

        Assert.NotEmpty(win10);
        Assert.All(win10, c => Assert.Equal(10240, c.MinOsBuild));
    }

    [Fact]
    public void Candidates_PackageWithoutTheRunningWindowsVersion_IsLeftOut()
    {
        // Goodix HRXRJ listed for Windows 10 only.
        string xml = Xps.Replace("osCode=\"W21H4\"", "osCode=\"IOT01\"", StringComparison.Ordinal).Replace("osCode=\"W21P4\"", "osCode=\"IOT01\"", StringComparison.Ordinal);

        Assert.Empty(XpsCandidates(xml: xml));
    }

    [Fact]
    public void Candidates_Arm64_HasNoX64Packages()
    {
        Assert.Empty(XpsCandidates(new TargetPlatform("arm64", 10, 0, 26100)));
    }

    [Fact]
    public void Candidates_OtherModel_IsLeftOut()
    {
        Assert.Empty(DellCatalog.Candidates(Utf8(Xps), "0C88", _win11));
    }

    [Fact]
    public void Candidates_PathLeavingTheFolder_IsLeftOut()
    {
        string xml = Xps.Replace("path=\"FOLDER10862629M/1/", "path=\"FOLDER10862629M/../../", StringComparison.Ordinal);

        Assert.DoesNotContain(XpsCandidates(xml: xml), c => c.Id == "HRXRJ");
    }

    [Fact]
    public void Candidates_PackageWithoutSha256_IsLeftOut()
    {
        string xml = Xps.Replace(
            "<Hash algorithm=\"SHA256\">03f211ebe6631ae3e85a60c2d6f49f4d647a56d202e2f8e1df5bad6c91021229</Hash>",
            string.Empty,
            StringComparison.Ordinal);

        Assert.DoesNotContain(XpsCandidates(xml: xml), c => c.Id == "HRXRJ");
    }

    [Fact]
    public void Candidates_ReadsADateWithoutTheSpaceAfterTheComma()
    {
        string xml = Xps.Replace("releaseDate=\"February 19, 2024\"", "releaseDate=\"February 19,2024\"", StringComparison.Ordinal);

        Assert.Equal(new DateOnly(2024, 2, 19), XpsCandidates(xml: xml).First(c => c.Id == "HRXRJ").Date);
    }

    [Fact]
    public void Candidates_NotAPlatformCatalog_Throws()
    {
        Assert.Throws<SourceException>(() => DellCatalog.Candidates(Utf8(Index), XpsSystemId, _win11));
    }

    [Fact]
    public void Candidates_NameDellsPage()
    {
        var realtek = XpsCandidates().First(c => c.Id == "7366F");
        Assert.Equal("https://www.dell.com/support/home/us/en/19/Drivers/DriversDetails?driverId=7366F", realtek.ReleaseNotes?.AbsoluteUri);
    }

    /// <summary>The page is opened in the user's browser, so only Dell's support site counts; the driver itself stays.</summary>
    [Theory]
    [InlineData("http://www.dell.com/support/home/x")]
    [InlineData("https://www.dell.com.example.com/support/home/x")]
    [InlineData("https://user@www.dell.com/support/home/x")]
    [InlineData("https://www.dell.com/other")]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    public void Candidates_AnotherPage_IsLeftOut(string address)
    {
        string xml = Xps.Replace("https://www.dell.com/support/home/us/en/19/Drivers/DriversDetails?driverId=7366F", address, StringComparison.Ordinal);

        Assert.Null(XpsCandidates(xml: xml).First(c => c.Id == "7366F").ReleaseNotes);
    }
}
