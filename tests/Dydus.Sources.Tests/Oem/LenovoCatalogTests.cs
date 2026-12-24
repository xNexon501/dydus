using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Dydus.Core.Drivers;
using Dydus.Core.Inf;
using Dydus.Sources.Oem;

namespace Dydus.Sources.Tests.Oem;

public class LenovoCatalogTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26200);

    private const string ThinkPadBios = "N32ET75W (1.51 )";

    /// <summary>Hardware IDs as a ThinkPad 20XW would report them (Intel Serial IO, Realtek audio codec, Lenovo ACPI devices).</summary>
    private static readonly string[] _devices =
    [
        @"PCI\VEN_8086&DEV_A0E8&SUBSYS_22C017AA&REV_20",
        @"PCI\VEN_8086&DEV_A0E8&SUBSYS_22C017AA",
        @"PCI\VEN_8086&DEV_A0E8",
        @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0287&SUBSYS_17AA22C0&REV_1003",
        @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0287&SUBSYS_17AA22C0",
        @"ACPI\VEN_LEN&DEV_0111",
        @"ACPI\LEN0111",
        @"ACPI\LEN0100",
    ];

    private static IReadOnlyList<LenovoPackageRef> CatalogPackages() =>
        LenovoCatalog.Packages(new MemoryStream(Fixtures.OemBytes("lenovo", "20XW_Win11.xml")));

    private static LenovoPackageRef RefOf(string descriptor) =>
        CatalogPackages().Single(p => p.Descriptor.AbsoluteUri.EndsWith("/" + descriptor, StringComparison.Ordinal));

    private static IReadOnlyList<DriverCandidate> Candidates(
        string descriptor,
        TargetPlatform? platform = null,
        string? bios = ThinkPadBios,
        IReadOnlyCollection<string>? devices = null) =>
        LenovoCatalog.Candidates(Fixtures.OemBytes("lenovo", descriptor), RefOf(descriptor), platform ?? _win11, bios, devices ?? _devices);

    [Theory]
    [InlineData("20xw", 26200, "https://download.lenovo.com/catalog/20XW_Win11.xml")]
    [InlineData("20XW", 19045, "https://download.lenovo.com/catalog/20XW_Win10.xml")]
    public void CatalogUri_PerWindowsVersion(string machineType, int build, string expected)
    {
        Assert.Equal(expected, LenovoCatalog.CatalogUri(machineType, new TargetPlatform("amd64", 10, 0, build))?.AbsoluteUri);
    }

    [Theory]
    [InlineData("arm64", "20XW")]
    [InlineData("amd64", "20X")]
    [InlineData("amd64", "20/W")]
    public void CatalogUri_OtherArchitectureOrBadMachineType_IsNull(string architecture, string machineType)
    {
        Assert.Null(LenovoCatalog.CatalogUri(machineType, new TargetPlatform(architecture, 10, 0, 26200)));
    }

    [Fact]
    public void Packages_AllButGraphics()
    {
        var packages = CatalogPackages();

        // 47 packages, 3 of them "Display and Video Graphics".
        Assert.Equal(44, packages.Count);
        Assert.All(packages, p =>
        {
            Assert.Equal("download.lenovo.com", p.Descriptor.Host);
            Assert.Equal(32, p.Sha256.Length);
        });
        Assert.DoesNotContain(packages, p => p.Category.Contains("Graphics", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("http://download.lenovo.com/pccbbs/mobiles/a.xml")]
    [InlineData("https://download.lenovo.com.evil.example/pccbbs/mobiles/a.xml")]
    [InlineData("https://download.lenovo.com:8443/pccbbs/mobiles/a.xml")]
    [InlineData("https://download.lenovo.com/pccbbs/mobiles/a.exe")]
    [InlineData("https://download.lenovo.com/pccbbs/mobiles/a.xml?x=1")]
    public void Packages_SkipsDescriptorsOffLenovosHost(string location)
    {
        string xml = $"""
            <packages count="1"><package><location>{location}</location><category>Audio</category>
            <checksum type="sha256">{new string('a', 64)}</checksum></package></packages>
            """;

        Assert.Empty(LenovoCatalog.Packages(new MemoryStream(Encoding.UTF8.GetBytes(xml))));
    }

    [Fact]
    public void Packages_SkipsMissingOrOtherChecksums()
    {
        const string xml = """
            <packages>
              <package><location>https://download.lenovo.com/pccbbs/mobiles/a.xml</location><checksum type="md5">00</checksum></package>
              <package><location>https://download.lenovo.com/pccbbs/mobiles/b.xml</location></package>
              <package><location>https://download.lenovo.com/pccbbs/mobiles/c.xml</location><checksum type="sha256">xyz</checksum></package>
            </packages>
            """;

        Assert.Empty(LenovoCatalog.Packages(new MemoryStream(Encoding.UTF8.GetBytes(xml))));
    }

    [Fact]
    public void Packages_NotACatalog_Throws()
    {
        Assert.Throws<SourceException>(() => LenovoCatalog.Packages(new MemoryStream(Encoding.UTF8.GetBytes("<ImagePal/>"))));
        Assert.Throws<SourceException>(() => LenovoCatalog.Packages(new MemoryStream(Encoding.UTF8.GetBytes("<!DOCTYPE x []><packages/>"))));
    }

    [Fact]
    public void Candidates_SerialIo()
    {
        var c = Assert.Single(Candidates("n32li04w_2_.xml"));

        Assert.Equal("Lenovo", c.Source);
        Assert.Equal("n32li04w", c.Id);
        Assert.Equal("Intel Serial IO Driver - 10 (1903 or later)/11 (21H2 or later)", c.Title);
        Assert.Equal("30.100.2129.8", c.Version.ToString());
        Assert.Equal(new DateOnly(2021, 7, 13), c.Date);
        Assert.Equal(22000, c.MinOsBuild);
        Assert.Equal(["amd64"], c.Architectures);
        Assert.Equal([@"ACPI\INT34C5", @"PCI\VEN_8086&DEV_A0E8", @"PCI\VEN_8086&DEV_A0E9", @"PCI\VEN_8086&DEV_A0EB"], c.HardwareIds);
        Assert.Equal("https://download.lenovo.com/pccbbs/mobiles/n32li04w.exe", c.Download!.Url.AbsoluteUri);
        Assert.Equal("n32li04w.exe", c.Download.FileName);
        Assert.Equal("217E9072A1E3253C514C6EAEF679A2007CE26CF035E9611F6F185708B830C2C1", Convert.ToHexString(c.Download.Sha256!));
        Assert.Equal(1416352, c.SizeBytes);
    }

    [Fact]
    public void Candidates_DescriptorNotMatchingTheCatalog_Throws()
    {
        byte[] bytes = Fixtures.OemBytes("lenovo", "n32li04w_2_.xml");
        bytes[^3] ^= 1;

        Assert.Throws<SourceException>(() => LenovoCatalog.Candidates(bytes, RefOf("n32li04w_2_.xml"), _win11, ThinkPadBios, _devices));
    }

    [Fact]
    public void Candidates_DependenciesFalse_None()
    {
        // No device the package names: its _PnPID dependency is false.
        Assert.Empty(Candidates("n32li04w_2_.xml", devices: [@"PCI\VEN_8086&DEV_1234"]));

        // Windows 10 1809: the package needs 1903 (18362) or later on Windows 10.
        Assert.Empty(Candidates("n32li04w_2_.xml", platform: new TargetPlatform("amd64", 10, 0, 17763)));
        Assert.Single(Candidates("n32li04w_2_.xml", platform: new TargetPlatform("amd64", 10, 0, 19045)));
    }

    [Fact]
    public void Candidates_PartialIdsBecomeTheDevicesFullIds_AndRangesGiveTheLowerBound()
    {
        var candidates = Candidates("n32a134w_2_.xml");

        var realtek = Assert.Single(candidates, c => c.Version.ToString() == "6.0.9764.1");
        Assert.Equal(
            [@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0287&SUBSYS_17AA22C0&REV_1003", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0287&SUBSYS_17AA22C0"],
            realtek.HardwareIds);
        Assert.Equal("https://download.lenovo.com/pccbbs/mobiles/n32a134w.html", realtek.ReleaseNotes?.AbsoluteUri);

        // The Intel SST entry names full IDs, kept as they are; "10.29.00.12108^".
        var intel = Assert.Single(candidates, c => c.Version.ToString() == "10.29.0.12108");
        Assert.Contains(@"PCI\VEN_8086&DEV_A0C8", intel.HardwareIds);
        Assert.Equal(new DateOnly(2025, 11, 12), intel.Date); // no _Driver/Date: the package's release date
    }

    [Fact]
    public void Candidates_PartialIdWithoutAMatchingDevice_IsLeftOut()
    {
        var candidates = Candidates("n32a134w_2_.xml", devices: [@"HDAUDIO\FUNC_01&VEN_10EC&DEV_02870&SUBSYS_17AA22C0"]);

        Assert.DoesNotContain(candidates, c => c.HardwareIds.Any(id => id.StartsWith("HDAUDIO", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(ThinkPadBios, @"ACPI\VEN_LEN&DEV_0111")]
    [InlineData("N23ET80W (1.55 )", @"SWC\LENOVOSMARTSTANDBY")]
    public void Candidates_DriverChosenByTheConditionsBesideIt(string bios, string expected)
    {
        var c = Assert.Single(Candidates("n25by28w_w10w11_2_.xml", bios: bios));

        Assert.Equal(expected, c.HardwareIds[0]);
    }

    [Fact]
    public void Candidates_UnknownBios_BothDrivers()
    {
        Assert.Equal(2, Candidates("n25by28w_w10w11_2_.xml", bios: null).Count);
    }

    [Fact]
    public void Candidates_DriverPackageInAnotherCategory_StillADriver()
    {
        // Lenovo files its thermal driver under "Software and Utilities"; the descriptor says driver (type 2).
        var c = Assert.Single(Candidates("n4ody12w_w10w11_2_.xml"));

        Assert.Equal("Software and Utilities", c.Class);
        Assert.Equal("2.2.111.0", c.Version.ToString());
    }

    [Theory]
    [InlineData("fwnva70_2_.xml")] // firmware (type 4)
    [InlineData("r2slf18w_2_.xml")] // driver, but detected through the registry: no _Driver
    public void Candidates_NotADriverOrNoDriverEntry_None(string descriptor)
    {
        Assert.Empty(Candidates(descriptor));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("pkg.exe /VERYSILENT /DIR=%PACKAGEPATH%")] // no /EXTRACT: a plain setup would install itself
    [InlineData("pkg.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT=\"YES\" /unp")]
    [InlineData("other.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT=\"YES\"")]
    [InlineData("pkg.exe /s /e /f %PACKAGEPATH%")]
    public void Candidates_NotLenovosExtractor_None(string? extract)
    {
        Assert.Empty(CandidatesOf(Descriptor(extract: extract)));
    }

    [Fact]
    public void Candidates_ExtractorSwitchesInAnyOrderOrCase_Accepted()
    {
        Assert.Single(CandidatesOf(Descriptor(extract: "PKG.EXE /extract=\"yes\" /VERYSILENT  /DIR=%PACKAGEPATH%")));
    }

    [Fact]
    public void Candidates_ExeOffTheDescriptorFolder_None()
    {
        string xml = Descriptor(file: "<Name>../evil.exe</Name>");

        Assert.Empty(CandidatesOf(xml));
        Assert.Single(CandidatesOf(Descriptor()));
    }

    [Fact]
    public void Candidates_DeeplyNestedConditions_DoNotThrow()
    {
        string nested = string.Concat(Enumerable.Repeat("<Not>", 5000)) + "<_OS><OS>WIN11</OS></_OS>" + string.Concat(Enumerable.Repeat("</Not>", 5000));

        Assert.Single(CandidatesOf(Descriptor(dependencies: nested)));
    }

    private const string LenovoExtract = "pkg.exe /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT=\"YES\"";

    private static string Descriptor(string file = "<Name>pkg.exe</Name>", string dependencies = "", string? extract = LenovoExtract) => $"""
        <Package id="pkg01w" version="1.0">
          {(extract is null ? "" : $"<ExtractCommand>{System.Security.SecurityElement.Escape(extract)}</ExtractCommand>")}
          <Title><Desc id="EN">Test driver</Desc></Title>
          <ReleaseDate>2026-01-02</ReleaseDate>
          <PackageType type="2" />
          <DetectInstall><_Driver><HardwareID><![CDATA[PCI\VEN_8086&DEV_A0E8]]></HardwareID><Version>1.2.3.4^</Version></_Driver></DetectInstall>
          <Dependencies>{dependencies}</Dependencies>
          <Files><Installer><File>{file}<CRC>{new string('A', 64)}</CRC><Size>10</Size></File></Installer></Files>
        </Package>
        """;

    private static IReadOnlyList<DriverCandidate> CandidatesOf(string xml)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(xml);
        var package = new LenovoPackageRef(new Uri("https://download.lenovo.com/pccbbs/mobiles/pkg01w_2_.xml"), SHA256.HashData(bytes), "Audio");
        return LenovoCatalog.Candidates(bytes, package, _win11, ThinkPadBios, _devices);
    }
}

public class LenovoConditionsTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26200);
    private static readonly TargetPlatform _win10 = new("amd64", 10, 0, 19045);

    private static bool? Eval(string xml, TargetPlatform? platform = null, string? bios = "N32ET75W (1.51 )") =>
        new LenovoConditions(platform ?? _win11, bios, [@"PCI\VEN_8086&DEV_A0E8&SUBSYS_22C017AA"]).Evaluate(XElement.Parse(xml));

    [Theory]
    [InlineData("WIN11", true)]
    [InlineData("WIN11.*", true)]
    [InlineData("WIN10", false)]
    [InlineData("WIN10-PRO.*", false)]
    [InlineData("WIN7", false)]
    [InlineData("WIN8.1", false)]
    [InlineData("WIN110", false)]
    [InlineData("LINUX", null)]
    [InlineData("WINX", null)]
    public void Os(string os, bool? expected)
    {
        Assert.Equal(expected, Eval($"<_OS><OS>{os}</OS></_OS>"));
    }

    [Fact]
    public void Os_Windows10_IgnoresTheEdition()
    {
        Assert.True(Eval("<_OS><OS>WIN10-ENT</OS></_OS>", _win10));
        Assert.False(Eval("<_OS><OS>WIN11</OS></_OS>", _win10));
    }

    [Theory]
    [InlineData("26200^", true)]
    [InlineData("26201^", false)]
    [InlineData("^26200", true)]
    [InlineData("^22631", false)]
    [InlineData("22000^26100", false)]
    [InlineData("22000^26200", true)]
    [InlineData("26200", true)]
    [InlineData("10.0.26200^", null)]
    [InlineData("^", null)]
    public void WindowsBuildVersion(string version, bool? expected)
    {
        Assert.Equal(expected, Eval($"<_WindowsBuildVersion><Version>{version}</Version></_WindowsBuildVersion>"));
    }

    [Theory]
    [InlineData("*", true)]
    [InlineData("N32ET*", true)]
    [InlineData("n32et*", true)]
    [InlineData("N23ET*", false)]
    [InlineData("N32ET75W", null)]
    [InlineData("N3*2ET*", null)]
    public void Bios(string level, bool? expected)
    {
        Assert.Equal(expected, Eval($"<_Bios><Level>{level}</Level></_Bios>"));
    }

    [Fact]
    public void Bios_UnknownVersion_OnlyStarIsTrue()
    {
        Assert.Null(Eval("<_Bios><Level>N32ET*</Level></_Bios>", bios: null));
        Assert.True(Eval("<_Bios><Level>*</Level></_Bios>", bios: null));
    }

    [Theory]
    [InlineData(@"PCI\VEN_8086&DEV_A0E8", true)]
    [InlineData(@"VEN_8086&DEV_A0E8", true)]
    [InlineData(@"PCI\VEN_8086&DEV_A0E", false)]
    [InlineData(@"PCI\VEN_8086&DEV_A0E9", false)]
    [InlineData(@"PCI\VEN_8086&DEV_*", null)]
    public void PnpId(string id, bool? expected)
    {
        Assert.Equal(expected, Eval($"<_PnPID><![CDATA[{id}]]></_PnPID>"));
    }

    [Fact]
    public void AddressWidth()
    {
        Assert.True(Eval("<_CPUAddressWidth><AddressWidth>64</AddressWidth></_CPUAddressWidth>"));
        Assert.False(Eval("<_CPUAddressWidth><AddressWidth>32</AddressWidth></_CPUAddressWidth>"));
    }

    [Theory]
    [InlineData("<And><_OS><OS>WIN11</OS></_OS><_ExternalDetection>x.exe</_ExternalDetection></And>", null)]
    [InlineData("<And><_OS><OS>WIN10</OS></_OS><_ExternalDetection>x.exe</_ExternalDetection></And>", false)]
    [InlineData("<Or><_OS><OS>WIN10</OS></_OS><_ExternalDetection>x.exe</_ExternalDetection></Or>", null)]
    [InlineData("<Or><_OS><OS>WIN11</OS></_OS><_ExternalDetection>x.exe</_ExternalDetection></Or>", true)]
    [InlineData("<Not><_ExternalDetection>x.exe</_ExternalDetection></Not>", null)]
    [InlineData("<Not><_OS><OS>WIN10</OS></_OS></Not>", true)]
    [InlineData("<Not><_OS><OS>WIN11</OS></_OS><_OS><OS>WIN11</OS></_OS></Not>", null)]
    [InlineData("<And></And>", true)]
    [InlineData("<Or></Or>", false)]
    [InlineData("<Something/>", null)]
    public void ThreeValuedLogic(string xml, bool? expected)
    {
        Assert.Equal(expected, Eval(xml));
    }

    [Theory]
    [InlineData("30.100.2129.8^", "30.100.2129.8")]
    [InlineData("6.0.9764.1^10.0", "6.0.9764.1")]
    [InlineData("1.2.3.4", "1.2.3.4")]
    [InlineData("^1.2", null)]
    [InlineData("  ", null)]
    public void LowerBound(string expression, string? expected)
    {
        Assert.Equal(expected, LenovoVersion.LowerBound(expression));
    }
}
