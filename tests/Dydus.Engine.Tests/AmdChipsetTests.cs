using Dydus.Core.DriverPackages;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Engine.Tests;

/// <summary>
/// The pure parts of AMD's chipset package: when it is checked, which folders are kept, and which INF a device gets.
/// The INFs are hand-written in the shape of AMD's (real vendor INFs are not committed); their IDs and versions are the
/// ones seen in package 8.11.26.148.
/// </summary>
public sealed class AmdChipsetTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);
    private static readonly TargetPlatform _win10 = new("amd64", 10, 0, 19045);

    private const string SmbusId = @"PCI\VEN_1022&DEV_790B";

    [Fact]
    public void Applies_AmdDesktop()
    {
        Assert.True(AmdChipset.Applies([Smbus()], _win11, isLaptop: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void Applies_NotOnLaptopsOrWhenUnknown(bool? isLaptop)
    {
        Assert.False(AmdChipset.Applies([Smbus()], _win11, isLaptop));
    }

    [Fact]
    public void Applies_NotWithoutAnAmdPlatformDevice()
    {
        var intel = new Device { InstanceId = @"PCI\VEN_8086&DEV_7A84\3&1", HardwareIds = [@"PCI\VEN_8086&DEV_7A84&SUBSYS_50011458"] };
        var radeon = new Device { InstanceId = @"PCI\VEN_1002&DEV_73BF\4&1", HardwareIds = [@"PCI\VEN_1002&DEV_73BF&SUBSYS_0E3A1002"] };

        // WHY a Radeon card alone doesn't count: it is AMD's graphics vendor ID (1002), not the platform's (1022).
        Assert.False(AmdChipset.Applies([intel, radeon], _win11, isLaptop: false));
    }

    [Fact]
    public void Applies_NotOnArm()
    {
        Assert.False(AmdChipset.Applies([Smbus()], _win11 with { Architecture = "arm64" }, isLaptop: false));
    }

    [Fact]
    public void Variant_FollowsTheWindowsVersion()
    {
        Assert.Equal("W11x64", AmdChipset.Variant(_win11));
        Assert.Equal("WTx64", AmdChipset.Variant(_win10));
    }

    [Fact]
    public void VariantFolders_KeepsOnlyTheDriverFoldersForThisWindows()
    {
        string[] files =
        [
            "AMD_Chipset_Drivers.msi",
            @"Chipset_Software\SMBus Driver\SMBus.msi",
            @"Chipset_Software\SMBus Driver\W11x64\SMBUSamd.inf",
            @"Chipset_Software\SMBus Driver\W11x64\SMBUSamd.cat",
            @"Chipset_Software\SMBus Driver\WTx64\SMBUSamd.inf",
            @"Chipset_Software\SFH Driver\W11x64\amdsfhkmdf\amdsfhkmdf.inf",
            @"Chipset_Software\AS4 Driver\WTx64\AmdAS4.inf",
            "Chipset_Software/PSP Driver/W11x64/amdpsp.inf",
        ];

        Assert.Equal(
            [@"Chipset_Software\PSP Driver\W11x64", @"Chipset_Software\SFH Driver\W11x64", @"Chipset_Software\SMBus Driver\W11x64"],
            AmdChipset.VariantFolders(files, "W11x64"));
        Assert.Equal(
            [@"Chipset_Software\AS4 Driver\WTx64", @"Chipset_Software\SMBus Driver\WTx64"],
            AmdChipset.VariantFolders(files, "WTx64"));
    }

    [Fact]
    public void Choose_SmbusGetsTheSmbusDriverNotTheInterfaceDriverThatAlsoListsIt()
    {
        // AMD's interface driver 2.0.0.29 lists the SMBus controller too, but is older than the installed 5.12.
        var package = Package(
            ("SMBus Driver", "SMBUSamd", "5.12.0.44", "09/09/2025", SmbusId),
            ("Interface_Driver", "AMDInterface", "2.0.0.29", "07/08/2026", SmbusId));

        var choice = AmdChipset.Choose(package, Smbus(), _win11, out string? reason);

        Assert.True(choice is not null, reason);
        Assert.Equal(@"Chipset_Software\SMBus Driver\W11x64\SMBUSamd.inf", choice.Inf.RelativePath);
        Assert.Equal("AMD chipset package", choice.Offer.Candidate.Source);
        Assert.Equal("8.11.26.148", choice.Offer.Candidate.Id);
        Assert.Equal(1, AmdChipset.Updates(package, Smbus(), _win11));
    }

    [Fact]
    public void Choose_SeveralFamilyDriversForTheSameDevice_OffersNone()
    {
        // AMD's power management driver: one folder per processor family, all listing the same ACPI ID.
        var package = Package(
            ("PMF Driver", "amdpmf", "26.10.24.0", "11/19/2026", @"ACPI\AMDI0102"),
            ("PMF_7040Series Driver", "amdpmf", "26.2.8.0", "03/19/2026", @"ACPI\AMDI0102"));
        var pmf = new Device
        {
            InstanceId = @"ACPI\AMDI0102\0",
            HardwareIds = [@"ACPI\AMDI0102", @"*AMDI0102"],
            Driver = new InstalledDriver { Version = "24.1.20.0", Date = new DateOnly(2024, 1, 1), InfPath = "oem20.inf", MatchingDeviceId = @"ACPI\AMDI0102", Provider = "Advanced Micro Devices" },
        };

        Assert.Null(AmdChipset.Choose(package, pmf, _win11, out _));
        Assert.Equal(2, AmdChipset.Updates(package, pmf, _win11));
    }

    [Fact]
    public void Choose_SameVersionAsInstalled_IsNotOffered()
    {
        var package = Package(("SMBus Driver", "SMBUSamd", "5.12.0.38", "05/01/2023", SmbusId));

        Assert.Null(AmdChipset.Choose(package, Smbus(), _win11, out _));
        Assert.Equal(0, AmdChipset.Updates(package, Smbus(), _win11));
    }

    [Fact]
    public void IsFrom_OnlyTheChipsetPackage()
    {
        Assert.True(AmdChipset.IsFrom(AmdChipset.Template(new Version(8, 11, 26, 148), new DateOnly(2026, 12, 3))));
        Assert.False(AmdChipset.IsFrom(AmdChipset.Template(new Version(8, 11, 26, 148), default) with { Source = "Windows Update" }));
    }

    /// <summary>AMD's SMBus controller on a B550 board with AMD's SMBus driver 5.12.0.38.</summary>
    private static Device Smbus() => new()
    {
        InstanceId = @"PCI\VEN_1022&DEV_790B&SUBSYS_88C51043&REV_61\3&11583659&0&A0",
        ClassName = "System",
        HardwareIds = [@"PCI\VEN_1022&DEV_790B&SUBSYS_88C51043&REV_61", @"PCI\VEN_1022&DEV_790B&SUBSYS_88C51043", @"PCI\VEN_1022&DEV_790B&CC_0C0500", @"PCI\VEN_1022&DEV_790B&CC_0C05"],
        CompatibleIds = [@"PCI\VEN_1022&DEV_790B&REV_61", SmbusId, @"PCI\VEN_1022&CC_0C0500", @"PCI\VEN_1022&CC_0C05", @"PCI\VEN_1022", @"PCI\CC_0C0500", @"PCI\CC_0C05"],
        Driver = new InstalledDriver { Version = "5.12.0.38", Date = new DateOnly(2023, 5, 1), InfPath = "oem12.inf", MatchingDeviceId = SmbusId, Provider = "Advanced Micro Devices, Inc" },
    };

    private static AmdChipsetPackage Package(params (string Folder, string Name, string Version, string Date, string Id)[] drivers)
    {
        var files = new List<string>();
        var infs = new List<PackageInf>();
        foreach (var (folder, name, version, date, id) in drivers)
        {
            string dir = $@"Chipset_Software\{folder}\W11x64";
            files.AddRange([$@"{dir}\{name}.inf", $@"{dir}\{name}.cat", $@"{dir}\{name}.sys"]);
            infs.Add(PackageInf.Read($@"{dir}\{name}.inf", DriverInf.FromFile(InfFile.Parse(Inf(name, version, date, id))), _win11));
        }

        return new AmdChipsetPackage(new Version(8, 11, 26, 148), new DateOnly(2026, 12, 3), @"C:\ProgramData\Dydus\amd-chipset\8.11.26.148-W11x64", files, infs, new Dictionary<string, string>());
    }

    private static string Inf(string name, string version, string date, string id) => $$"""
        [Version]
        Signature   = "$WINDOWS NT$"
        Class       = System
        ClassGuid   = {4d36e97d-e325-11ce-bfc1-08002be10318}
        Provider    = %AMD%
        CatalogFile = {{name}}.cat
        DriverVer   = {{date}},{{version}}

        [Manufacturer]
        %AMD% = AMD, NTamd64.10.0...22000

        [AMD.NTamd64.10.0...22000]
        %Desc% = Install, {{id}}

        [SourceDisksNames]
        1 = %Disk%

        [SourceDisksFiles]
        {{name}}.sys = 1

        [Strings]
        AMD = "Advanced Micro Devices, Inc"
        Desc = "AMD device"
        Disk = "AMD driver disk"
        """;
}
