using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.Intel;
using Dydus.Sources.Oem;
using Dydus.Windows.Trust;

namespace Dydus.Engine.Tests;

/// <summary>The PC makers' catalogs and packages: which source a PC gets, and which INF of a package is installed.</summary>
public class OemTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26100);

    private const string Id = "PCI\\VEN_8086&DEV_A0E8&SUBSYS_0A2A1028";

    private static SystemInfo System(string? maker, string? product = null, string? sku = null, string? board = null) => new()
    {
        OsVersion = "10.0.26100",
        OsBuild = 26100,
        Architecture = "amd64",
        SystemManufacturer = maker,
        SystemProductName = product,
        SystemSku = sku,
        BaseBoardProduct = board,
    };

    // OemCatalogs

    [Fact]
    public void SourceFor_EachMakerByItsModelKey()
    {
        Assert.Equal(DellCatalog.SourceName, OemCatalogs.SourceFor(System("Dell Inc.", sku: "0A2A")));
        Assert.Equal(HpCatalog.SourceName, OemCatalogs.SourceFor(System("HP", board: "8A7F")));
        Assert.Equal(LenovoCatalog.SourceName, OemCatalogs.SourceFor(System("LENOVO", product: "20XWCTO1WW")));
        Assert.Equal(AcerCatalog.SourceName, OemCatalogs.SourceFor(System("Acer", product: "TravelMate P614-53")));
        Assert.Equal(AsusCatalog.SourceName, OemCatalogs.SourceFor(System("ASUSTeK COMPUTER INC.", board: "GA403UV")));
    }

    [Fact]
    public void SourceFor_OtherMakerOrNoModelKey_None()
    {
        Assert.Null(OemCatalogs.SourceFor(System("ASUSTeK COMPUTER INC.", product: "ROG")));
        Assert.Null(OemCatalogs.SourceFor(System(null)));

        // Dell without the 4-hex-digit SKU, HP without the board ID: the catalog can't be found, so no source.
        Assert.Null(OemCatalogs.SourceFor(System("Dell Inc.", sku: "")));
        Assert.Null(OemCatalogs.SourceFor(System("HP", board: "not-hex")));
    }

    [Fact]
    public void Hosts_EachMakerItsOwn_OthersRefused()
    {
        Assert.Same(DellCatalog.Hosts, OemCatalogs.Hosts(DellCatalog.SourceName));
        Assert.Same(HpCatalog.Hosts, OemCatalogs.Hosts(HpCatalog.SourceName));
        Assert.Same(LenovoCatalog.Hosts, OemCatalogs.Hosts(LenovoCatalog.SourceName));
        Assert.Same(AcerCatalog.Hosts, OemCatalogs.Hosts(AcerCatalog.SourceName));
        Assert.Same(AsusCatalog.Hosts, OemCatalogs.Hosts(AsusCatalog.SourceName));
        Assert.Same(IntelDriverList.Hosts, OemCatalogs.Hosts(IntelDriverList.SourceName));
        Assert.Throws<ArgumentOutOfRangeException>(() => OemCatalogs.Hosts("Microsoft Update Catalog"));
    }

    [Fact]
    public void PackageSigners_DellAcceptsItsOldCertificateToo()
    {
        Assert.Equal([ExpectedSigner.Dell, ExpectedSigner.DellLegacy], OemCatalogs.PackageSigners(DellCatalog.SourceName));
        Assert.Equal([ExpectedSigner.Hp], OemCatalogs.PackageSigners(HpCatalog.SourceName));
        Assert.Equal([ExpectedSigner.Lenovo], OemCatalogs.PackageSigners(LenovoCatalog.SourceName));
        Assert.Equal([ExpectedSigner.Asus], OemCatalogs.PackageSigners(AsusCatalog.SourceName));
        Assert.Equal([ExpectedSigner.Intel], OemCatalogs.PackageSigners(IntelDriverList.SourceName));
    }

    [Fact]
    public void PackageSigners_AcerHasNone()
    {
        // WHY: Acer's packs are unsigned; only Microsoft's WHQL signature on each INF counts (AcerPacks never runs anything).
        Assert.Throws<ArgumentOutOfRangeException>(() => OemCatalogs.PackageSigners(AcerCatalog.SourceName));
    }

    // AcerPacks

    private static readonly AcerPack _pack = new(
        "TravelMate P614-53", new DateOnly(2026, 11, 20), "1.0", new Uri("https://global-download.acer.com/x/TMP614-53.zip"), new byte[16], "TMP614-53.zip");

    [Fact]
    public void Template_NamesThisReleaseOfThePack()
    {
        var template = AcerPacks.Template(_pack);

        Assert.Equal(AcerCatalog.SourceName, template.Source);
        Assert.Equal("TMP614-53.zip@2026-11-20", template.Id);
        Assert.Equal("TravelMate P614-53 driver pack (2026-11-20)", template.Title);
        Assert.Equal(new DateOnly(2026, 11, 20), template.Date);
    }

    [Theory]
    [InlineData("Audio\\Realtek\\x.inf", "Audio\\Realtek", true)]
    [InlineData("audio\\realtek\\sub\\x.sys", "Audio\\Realtek", true)]
    [InlineData("Audio\\RealtekOther\\x.inf", "Audio\\Realtek", false)]
    [InlineData("Audio\\x.inf", "Audio\\Realtek", false)]
    [InlineData("readme.txt", "", true)]
    [InlineData("Audio\\x.inf", "", false)]
    public void InFolder_FolderAndBelow_RootOnlyItsOwnFiles(string file, string folder, bool expected)
    {
        Assert.Equal(expected, AcerPacks.InFolder(file, folder));
    }

    [Fact]
    public void Needed_TheInfsFolderCatalogSourceFilesAndCopiedInfs()
    {
        var main = Read(Inf(catalog: "audio.cat", files: "rt.sys = 1", extra: "[Install.CopyINF]\r\nCopyINF = Ext\\ext.inf"), "Audio\\audio.inf");
        var ext = Read(Inf(catalog: "ext.cat", files: "ext.dll = 1"), "Audio\\Ext\\ext.inf");
        var byPath = new Dictionary<string, PackageInf>(StringComparer.OrdinalIgnoreCase) { [ext.RelativePath] = ext };

        var needed = AcerPacks.Needed(main, byPath).ToList();

        Assert.Equal(
            [
                ("Audio", true), ("Audio\\audio.inf", false), ("Audio\\audio.cat", false), ("Audio\\drivers\\rt.sys", false),
                ("Audio\\Ext", true), ("Audio\\Ext\\ext.inf", false), ("Audio\\Ext\\ext.cat", false), ("Audio\\Ext\\drivers\\ext.dll", false),
            ],
            needed);
    }

    [Fact]
    public void Needed_CopiedInfNotReadable_ItsWholeFolder()
    {
        var main = Read(Inf(extra: "[Install.CopyINF]\r\nCopyINF = Ext\\ext.inf"), "Audio\\audio.inf");

        var needed = AcerPacks.Needed(main, new Dictionary<string, PackageInf>(StringComparer.OrdinalIgnoreCase)).ToList();

        Assert.Equal(("Audio\\Ext", true), needed[^1]);
    }

    [Fact]
    public void Needed_CopyInfOutsideThePackage_OnlyTheInfsOwnFiles()
    {
        // The install refuses such an INF anyway; unpacking its own folder is enough to report that.
        var main = Read(Inf(extra: "[Install.CopyINF]\r\nCopyINF = ..\\Other\\ext.inf"), "Audio\\audio.inf");

        var needed = AcerPacks.Needed(main, new Dictionary<string, PackageInf>(StringComparer.OrdinalIgnoreCase)).ToList();

        Assert.Equal([("Audio", true), ("Audio\\audio.inf", false), ("Audio\\x.cat", false), ("Audio\\drivers\\x.sys", false)], needed);
    }

    // OemPackage.Choose: the cases that end before the package's signature is checked.

    private static string Inf(
        string version = "2.0.0.0",
        string ids = Id,
        string models = "NTamd64.10.0...19041",
        string classGuid = "{4d36e97d-e325-11ce-bfc1-08002be10318}",
        string catalog = "x.cat",
        string files = "x.sys = 1",
        string extra = "") => $$"""
        [Version]
        Signature   = "$WINDOWS NT$"
        Class       = System
        ClassGuid   = {{classGuid}}
        Provider    = %Intel%
        CatalogFile = {{catalog}}
        DriverVer   = 06/01/2026,{{version}}

        [Manufacturer]
        %Intel% = Intel, {{models}}

        [Intel.{{models}}]
        %Desc% = Install, {{ids}}

        [Install]

        [SourceDisksNames]
        1 = %Disk%,,,\drivers

        [SourceDisksFiles]
        {{files}}

        {{extra}}

        [Strings]
        Intel = "Intel Corporation"
        Desc = "Intel Serial IO I2C Host Controller"
        Disk = "Driver disk"
        """;

    private static PackageInf Read(string text, string path = "x.inf") =>
        PackageInf.Read(path, DriverInf.FromFile(InfFile.Parse(text)), _win11);

    private static Device Device() => new()
    {
        InstanceId = Id + "\\3&11583659&0&A3",
        FriendlyName = "Intel Serial IO I2C Host Controller",
        HardwareIds = [Id],
        Driver = new InstalledDriver { Version = "1.0.0.0", Date = new DateOnly(2025, 1, 1), Provider = "Intel Corporation", MatchingDeviceId = Id },
    };

    private static DriverOffer Offer()
    {
        var candidate = new DriverCandidate
        {
            Source = DellCatalog.SourceName,
            Id = "XYZ01",
            Title = "Intel Serial IO Driver",
            Version = new DriverVersion(2, 0, 0, 0),
            Date = new DateOnly(2026, 6, 1),
            HardwareIds = [Id],
        };
        return new DriverOffer(candidate, Id, 0);
    }

    private static VerifiedPackage? Choose(PackageInf inf, out string? notAnUpdate) =>
        OemPackage.Choose("C:\\work\\package", ["x.inf", "x.cat", "drivers\\x.sys"], [inf], new Dictionary<string, string>(), Device(), Offer(), _win11, TestContext.Current.CancellationToken, out notAnUpdate);

    [Fact]
    public void Choose_InfNotNewer_NotAnUpdateWithTheReason()
    {
        var package = Choose(Read(Inf(version: "1.0.0.0")), out string? notAnUpdate);

        Assert.Null(package);
        Assert.NotNull(notAnUpdate);
        Assert.Contains("is not an update for this device", notAnUpdate, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_NoInfNamesTheDevice_MakersSetupInstallsIt()
    {
        var package = Choose(Read(Inf(ids: "ACPI\\INT_TGL_SINIT")), out string? notAnUpdate);

        Assert.Null(package);
        Assert.Equal("Dell's package has no driver of its own (INF) for this device; Dell's setup installs it, and DYDUŚ doesn't run that", notAnUpdate);
    }

    [Fact]
    public void Choose_OnlyAnExtensionInfNamesTheDevice_MakersSetupInstallsIt()
    {
        var extension = Read(Inf(classGuid: "{e2f84ce7-8efa-411c-aa69-97454ca4cb57}"));

        var package = Choose(extension, out string? notAnUpdate);

        Assert.Null(package);
        Assert.StartsWith("Dell's package has no driver of its own (INF)", notAnUpdate, StringComparison.Ordinal);
    }

    [Fact]
    public void Choose_InfNamesTheDeviceOnlyForAnotherWindows_PackageDoesNotFit()
    {
        // The device is named, but only in the ARM64 models: the package is not for this system, which is an error.
        var arm = Read(Inf(models: "NTarm64.10.0...19041"));

        var ex = Assert.Throws<PackageVerificationException>(() => Choose(arm, out _));

        Assert.Equal("no INF in the package lists this device for this system", ex.Message);
    }
}
