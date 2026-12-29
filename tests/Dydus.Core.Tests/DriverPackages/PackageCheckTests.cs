using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.DriverPackages;

public class PackageCheckTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);

    // Intel AX210 on the dev PC: driver 24.40.0.4 (2026-04-13), matched on ...&SUBSYS_00208086.
    private const string Ax210Subsys = "PCI\\VEN_8086&DEV_2725&SUBSYS_00208086";
    private const string Ax210Dev = "PCI\\VEN_8086&DEV_2725";

    private static readonly Lazy<HardwareDump> _devPc = new(() => FixtureDumps.Load(FixtureDumps.DevPc));

    private static Device Ax210() => FixtureDumps.DeviceWithHardwareId(_devPc.Value, Ax210Subsys);

    // Hand-written in the shape of a real vendor Wi-Fi INF (real vendor INFs are not committed).
    private static string Inf(
        string version = "24.80.0.1",
        string date = "06/01/2026",
        string ids = Ax210Subsys,
        string catalog = "CatalogFile.NTamd64 = netwtw.cat",
        string files = "Netwtw.sys = 1\r\nNetwtw.dat = 1,fw") => $$"""
        [Version]
        Signature   = "$WINDOWS NT$"
        Class       = Net
        ClassGuid   = {4d36e972-e325-11ce-bfc1-08002be10318}
        Provider    = %Intel%
        CatalogFile = wrong.cat
        {{catalog}}
        DriverVer   = {{date}},{{version}}

        [Manufacturer]
        %Intel% = Intel, NTamd64.10.0...19041

        [Intel.NTamd64.10.0...19041]
        %Ax210.Desc% = Install, {{ids}}

        [SourceDisksNames]
        1 = %Disk%,,,\drivers

        [SourceDisksFiles]
        {{files}}

        [Strings]
        Intel = "Intel Corporation"
        Ax210.Desc = "Intel(R) Wi-Fi 6E AX210 160MHz"
        Disk = "Intel Wi-Fi driver disk"
        """;

    private static readonly string[] _files = ["netwtw.inf", "netwtw.cat", "drivers\\Netwtw.sys", "drivers\\fw\\Netwtw.dat", "readme.txt"];

    private static PackageInf Read(string text, string path = "netwtw.inf") =>
        PackageInf.Read(path, DriverInf.FromFile(InfFile.Parse(text)), _win11);

    [Fact]
    public void AsCandidate_NamesTheInfWithoutItsFolder() =>
        Assert.Equal("rt68cx21x64sta.inf", Read(Inf(), "WIN11\\64\\rt68cx21x64sta.inf").AsCandidate(CatalogOffer().Candidate, _win11)?.InfName);

    /// <summary>The offer the catalog made, ranked the normal way against the real device.</summary>
    private static DriverOffer CatalogOffer(string version = "24.80.0.1", string date = "2026-06-01")
    {
        var candidate = new DriverCandidate
        {
            Source = "Microsoft Update Catalog",
            Id = "guid",
            Title = $"Intel net Driver Update ({version})",
            Version = DriverVersion.ParseOrNull(version)!.Value,
            Date = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture),
            Architectures = ["amd64"],
            MinOsBuild = 26100,
            HardwareIds = [Ax210Subsys],
        };
        return DriverRanker.Check(Ax210(), _win11, [candidate]).Best!;
    }

    private static string FirmwareInf() => Inf()
        .Replace("Class       = Net", "Class       = Firmware", StringComparison.Ordinal)
        .Replace("4d36e972-e325-11ce-bfc1-08002be10318", "f2e7dd72-6468-4e36-b6f1-6488f42c1b52", StringComparison.Ordinal);

    /// <summary>A device gets the firmware class from the very INF, so a list can offer it like any other driver.</summary>
    [Fact]
    public void Firmware_IsNeverInstalled()
    {
        var inf = Read(FirmwareInf());

        Assert.Null(Choose(inf, out string? reason));
        Assert.Contains("firmware", reason, StringComparison.Ordinal);
        Assert.False(PackageCheck.CanBeTheDriver(inf.Inf));
        Assert.Null(PackageCheck.ChooseUpdate([inf], _files, Ax210(), CatalogOffer().Candidate, _win11, out _, out _));
    }

    [Fact]
    public void TheInfsOwnDate_IsNoPublishedDate()
    {
        var listed = CatalogOffer().Candidate with { Date = new DateOnly(2026, 12, 8), DateIsRelease = true };

        var choice = PackageCheck.ChooseUpdate([Read(Inf())], _files, Ax210(), listed, _win11, out _, out _)!;

        Assert.Equal(new DateOnly(2026, 6, 1), choice.Offer.Candidate.Date);
        Assert.False(choice.Offer.Candidate.DateIsRelease);
    }

    private static PackageChoice? Choose(PackageInf inf, out string? reason, DriverOffer? offer = null, string[]? files = null) =>
        PackageCheck.Choose([inf], files ?? _files, Ax210(), offer ?? CatalogOffer(), _win11, out reason);

    [Fact]
    public void Read_TakesTheArchitectureCatalogAndResolvesDiskPaths()
    {
        var inf = Read(Inf());

        Assert.Equal("netwtw.cat", inf.CatalogFile);
        Assert.Equal(["drivers\\Netwtw.sys", "drivers\\fw\\Netwtw.dat"], inf.SourceFiles);
        Assert.Equal([Ax210Subsys], inf.HardwareIds);
    }

    [Fact]
    public void Read_InfInASubfolder_ResolvesNextToIt()
    {
        var inf = Read(Inf(), "pkg\\netwtw.inf");

        Assert.Equal("pkg\\netwtw.cat", inf.CatalogFile);
        Assert.Equal("pkg\\drivers\\Netwtw.sys", inf.SourceFiles[0]);
    }

    [Theory]
    [InlineData("..\\..\\Windows\\System32\\evil.sys = 1")]
    [InlineData("evil.sys = 1,..\\..")]
    [InlineData("evil.sys = 1,C:\\Windows")]
    [InlineData("evil.sys = 1,.\\..\\..")]
    [InlineData("evil.sys = 1,x64\\.\\..\\..\\..")]
    public void Read_FileOutsideThePackage_Throws(string files) =>
        Assert.Throws<InfFormatException>(() => Read(Inf(files: files)));

    [Theory]
    [InlineData("Netwtw.sys = 1,.", "drivers\\Netwtw.sys")]
    [InlineData("Netwtw.sys = 1,.\\x64", "drivers\\x64\\Netwtw.sys")]
    [InlineData("Netwtw.sys = 1,x64\\.\\", "drivers\\x64\\Netwtw.sys")]
    public void Read_DotSegments_StayInsideThePackage(string files, string expected) =>
        Assert.Equal([expected], Read(Inf(files: files)).SourceFiles);

    [Fact]
    public void Choose_MatchingPackage_ReRanksOnTheSameId()
    {
        var choice = Choose(Read(Inf()), out string? reason);

        Assert.Null(reason);
        Assert.NotNull(choice);
        Assert.Equal(Ax210Subsys, choice.Offer.MatchedId, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(new DateOnly(2026, 6, 1), choice.Offer.Candidate.Date);
        Assert.Equal("Intel Corporation", choice.Offer.Candidate.Provider);
    }

    [Fact]
    public void Choose_VersionDiffersFromTheOffer_IsRefused()
    {
        Assert.Null(Choose(Read(Inf(version: "24.80.0.2")), out string? reason));
        Assert.Contains("version", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_InfIsADowngrade_IsRefusedEvenIfTheOfferSaidOtherwise()
    {
        // A tampered cache could offer anything; the INF decides. 24.30 is older than the installed 24.40.0.4.
        var offer = CatalogOffer() with { Candidate = CatalogOffer().Candidate with { Version = new DriverVersion(24, 30, 0, 1) } };

        Assert.Null(Choose(Read(Inf(version: "24.30.0.1")), out string? reason, offer));
        Assert.Contains("not an update", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_InfDateOlderThanInstalled_IsRefused()
    {
        Assert.Null(Choose(Read(Inf(date: "01/01/2025")), out string? reason));
        Assert.Contains("OlderDate", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_InfOnlyListsALessSpecificId_IsRefused()
    {
        Assert.Null(Choose(Read(Inf(ids: Ax210Dev)), out string? reason));
        Assert.Contains("no INF", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_CatalogNotInThePackage_IsRefused()
    {
        Assert.Null(Choose(Read(Inf()), out string? reason, files: ["netwtw.inf", "drivers\\Netwtw.sys", "drivers\\fw\\Netwtw.dat"]));
        Assert.Contains("catalog", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_NoCatalogNamed_IsRefused()
    {
        string text = Inf(catalog: "").Replace("CatalogFile = wrong.cat", "", StringComparison.Ordinal);

        Assert.Null(Choose(Read(text), out string? reason));
        Assert.Contains("no catalog", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_SourceFileMissing_IsRefused()
    {
        Assert.Null(Choose(Read(Inf()), out string? reason, files: ["netwtw.inf", "netwtw.cat", "drivers\\Netwtw.sys"]));
        Assert.Contains("Netwtw.dat", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_TwoInfsListTheId_IsRefused()
    {
        var a = Read(Inf(), "a\\netwtw.inf");
        var b = Read(Inf(), "b\\netwtw.inf");

        Assert.Null(PackageCheck.Choose([a, b], _files, Ax210(), CatalogOffer(), _win11, out string? reason));
        Assert.Contains("2 INFs", reason, StringComparison.Ordinal);
    }

    private static string ExtensionInf() => Inf()
        .Replace("Class       = Net", "Class       = Extension", StringComparison.Ordinal)
        .Replace("{4d36e972-e325-11ce-bfc1-08002be10318}", "{e2f84ce7-8efa-411c-aa69-97454ca4cb57}", StringComparison.Ordinal);

    [Fact]
    public void Choose_OnlyAnExtensionInfListsTheId_IsRefused()
    {
        // Everything else fits: ID, version, date, catalog and files. Windows would report success for it.
        Assert.Null(Choose(Read(ExtensionInf()), out string? reason));
        Assert.Contains(PackageCheck.AddonNotDriver, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_ExtensionInfNextToTheDriver_TakesTheDriver()
    {
        string[] files = ["base\\netwtw.inf", "base\\netwtw.cat", "base\\drivers\\Netwtw.sys", "base\\drivers\\fw\\Netwtw.dat", "ext\\netwtw.inf"];

        var choice = PackageCheck.Choose(
            [Read(ExtensionInf(), "ext\\netwtw.inf"), Read(Inf(), "base\\netwtw.inf")], files, Ax210(), CatalogOffer(), _win11, out string? reason);

        Assert.Null(reason);
        Assert.Equal("base\\netwtw.inf", choice?.Inf.RelativePath);
    }

    [Fact]
    public void Choose_ModelsOnlyForArm64_IsRefused()
    {
        string text = Inf().Replace("NTamd64.10.0...19041", "NTarm64.10.0...19041", StringComparison.Ordinal);

        Assert.Null(Choose(Read(text), out string? reason));
        Assert.Contains("no INF", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void CopiedInfs_ResolvesNextToTheInfFromAnySection()
    {
        // As in AMD's display INF: subfolder paths with ".\", repeated in several install sections, and a bare name.
        string text = Inf() + """

            [Install.NT]
            CopyINF = .\amdxe\amdxe.inf
            CopyINF = .\amdfendr\amdfendr.inf, other.inf

            [Install2.NT]
            copyinf=.\amdxe\amdxe.inf
            """;

        Assert.Equal(
            ["pkg\\amdxe\\amdxe.inf", "pkg\\amdfendr\\amdfendr.inf", "pkg\\other.inf"],
            Read(text, "pkg\\netwtw.inf").CopiedInfs());
    }

    [Fact]
    public void CopiedInfs_OutsideThePackage_Throws()
    {
        var inf = Read(Inf() + "\r\n[Install.NT]\r\nCopyINF = ..\\..\\evil.inf\r\n");

        Assert.Throws<InfFormatException>(() => inf.CopiedInfs());
    }

    [Fact]
    public void CopiedInfs_NoneNamed_IsEmpty()
    {
        Assert.Empty(Read(Inf()).CopiedInfs());
    }

    /// <summary>What a vendor package says before its INF is read: version and date are filled in from the INF.</summary>
    private static readonly DriverCandidate _vendorTemplate = new()
    {
        Source = "Vendor package",
        Id = "26.11.2",
        Title = "Vendor driver 26.11.2",
        Version = new DriverVersion(0, 0, 0, 0),
        Date = DateOnly.MinValue,
    };

    private static PackageChoice? ChooseUpdate(PackageInf[] infs, out string? reason, string[]? files = null) =>
        ChooseUpdate(infs, out reason, out _, files);

    private static PackageChoice? ChooseUpdate(PackageInf[] infs, out string? reason, out bool notAnUpdate, string[]? files = null) =>
        PackageCheck.ChooseUpdate(infs, files ?? _files, Ax210(), _vendorTemplate, _win11, out reason, out notAnUpdate);

    [Fact]
    public void ChooseUpdate_TakesVersionAndDateFromTheInf()
    {
        var choice = ChooseUpdate([Read(Inf())], out string? reason);

        Assert.Null(reason);
        Assert.NotNull(choice);
        Assert.Equal(new DriverVersion(24, 80, 0, 1), choice.Offer.Candidate.Version);
        Assert.Equal(new DateOnly(2026, 6, 1), choice.Offer.Candidate.Date);
        Assert.Equal("Vendor package", choice.Offer.Candidate.Source);
        Assert.Equal(Ax210Subsys, choice.Offer.MatchedId, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ChooseUpdate_PicksTheInfForTheDeviceAmongOthers()
    {
        var other = Read(Inf(ids: "PCI\\VEN_8086&DEV_9999"), "other\\other.inf");
        var mine = Read(Inf(), "netwtw.inf");

        Assert.Equal("netwtw.inf", ChooseUpdate([other, mine], out _)?.Inf.RelativePath);
    }

    [Fact]
    public void ChooseUpdate_SameVersionAsInstalled_IsNotAnUpdate()
    {
        // The dev PC's AX210 runs 24.40.0.4.
        Assert.Null(ChooseUpdate([Read(Inf(version: "24.40.0.4", date: "04/13/2026"))], out string? reason, out bool notAnUpdate));
        Assert.True(notAnUpdate);
        Assert.Equal("the package's driver 24.40.0.4 is not an update for this device (NotNewerVersion)", reason);
    }

    [Fact]
    public void ChooseUpdate_NoInfForTheDevice_IsRefused()
    {
        Assert.Null(ChooseUpdate([Read(Inf(ids: "PCI\\VEN_8086&DEV_9999"))], out string? reason, out bool notAnUpdate));
        Assert.False(notAnUpdate);
        Assert.Equal("no INF in the package lists this device for this system", reason);
    }

    /// <summary>The INF lists the whole chip and leaves out one exact model, as AMD's display INF does for a Lenovo laptop.</summary>
    private static string InfWithout(string id, string ids = Ax210Subsys) => Inf(ids: ids).Replace("[SourceDisksNames]", $"[Install]\r\nExcludeID = {id}\r\n\r\n[SourceDisksNames]", StringComparison.Ordinal);

    [Fact]
    public void ChooseUpdate_TheInfLeavesTheDeviceOut_IsRememberedAsNoUpdate()
    {
        string exact = Ax210().HardwareIds[0];

        Assert.Null(ChooseUpdate([Read(InfWithout(exact))], out string? reason, out bool notAnUpdate));
        Assert.True(notAnUpdate);
        Assert.Equal("netwtw.inf leaves this device out (ExcludeID)", reason);
    }

    [Fact]
    public void ChooseUpdate_TheInfLeavesAnotherDeviceOut_IsAnUpdate()
    {
        Assert.NotNull(ChooseUpdate([Read(InfWithout("PCI\\VEN_8086&DEV_2725&SUBSYS_382717AA"))], out string? reason));
        Assert.Null(reason);
    }

    [Fact]
    public void Choose_TheInfLeavesTheDeviceOut_IsRefused()
    {
        Assert.Null(Choose(Read(InfWithout(Ax210().HardwareIds[0].ToLowerInvariant())), out string? reason));
        Assert.Equal("netwtw.inf leaves this device out (ExcludeID)", reason);
    }

    [Fact]
    public void ChooseUpdate_NeedsANewerWindows_IsNoRankingRefusal()
    {
        // A Windows update can change this, so it must not hide the release for the device.
        Assert.Null(ChooseUpdate([Read(Inf().Replace("10.0...19041", "10.0...99999", StringComparison.Ordinal))], out _, out bool notAnUpdate));
        Assert.False(notAnUpdate);
    }

    [Fact]
    public void ChooseUpdate_TwoInfsAreAnUpdate_IsRefused()
    {
        Assert.Null(ChooseUpdate([Read(Inf(), "a\\netwtw.inf"), Read(Inf(), "b\\netwtw.inf")], out string? reason, out bool notAnUpdate));
        Assert.False(notAnUpdate);
        Assert.Equal("2 INFs in the package are an update for this device", reason);
    }

    [Fact]
    public void ChooseUpdate_ExtensionInfForTheSameDevice_IsNotASecondCandidate()
    {
        string[] files = ["base\\netwtw.inf", "base\\netwtw.cat", "base\\drivers\\Netwtw.sys", "base\\drivers\\fw\\Netwtw.dat", "ext\\netwtw.inf"];

        var choice = ChooseUpdate([Read(Inf(), "base\\netwtw.inf"), Read(ExtensionInf(), "ext\\netwtw.inf")], out string? reason, files);

        Assert.Null(reason);
        Assert.Equal("base\\netwtw.inf", choice?.Inf.RelativePath);
    }

    [Fact]
    public void ChooseUpdate_KeepsThePackageRules()
    {
        Assert.Null(ChooseUpdate([Read(Inf())], out string? reason, out bool notAnUpdate, ["netwtw.inf", "netwtw.cat", "drivers\\Netwtw.sys"]));
        Assert.False(notAnUpdate);
        Assert.Contains("Netwtw.dat", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_ArchitectureSectionWinsOverTheGeneralOneForTheSameFile()
    {
        // As in Intel's PTIMon and ICCWDT INFs: the general section names the x86 copy, .amd64 the x64 one.
        string text = Inf(files: "Netwtw.sys = 1,x86\r\nNetwtw.dat = 1,fw")
            + "\r\n[SourceDisksFiles.amd64]\r\nNETWTW.sys = 1,x64\r\n[SourceDisksFiles.x86]\r\nother.sys = 1\r\n";

        Assert.Equal(["drivers\\fw\\Netwtw.dat", "drivers\\x64\\NETWTW.sys"], Read(text).SourceFiles.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("{e2f84ce7-8efa-411c-aa69-97454ca4cb57}", Ax210Subsys, true)] // extension INF
    [InlineData("{5c4c3332-344d-483c-8739-259e934c9cc8}", @"SWC\VEN_8086&AID_0001", true)] // software component
    [InlineData("{4d36e972-e325-11ce-bfc1-08002be10318}", Ax210Subsys, false)] // the driver of real hardware
    [InlineData("{5c4c3332-344d-483c-8739-259e934c9cc8}", @"SWC\VEN_8086&AID_0001," + Ax210Subsys, false)] // also real hardware
    public void CanBeAnAddon_OnlyExtensionsAndSoftwareComponents(string classGuid, string ids, bool expected) =>
        Assert.Equal(expected, PackageCheck.CanBeAnAddon(Read(Inf(ids: ids).Replace("{4d36e972-e325-11ce-bfc1-08002be10318}", classGuid, StringComparison.Ordinal))));
}
