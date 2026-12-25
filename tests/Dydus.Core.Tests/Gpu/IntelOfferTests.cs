using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Gpu;

public class IntelOfferTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);

    // Intel UHD 750 on the dev PC: 32.0.101.7085 (2026-03-03), Intel's INF matched on the board's SUBSYS ID.
    private const string Subsys = @"PCI\VEN_8086&DEV_4C8A&SUBSYS_D0001458";
    private const string ClassCode = @"PCI\VEN_8086&DEV_4C8A&CC_0300";

    private static readonly Lazy<HardwareDump> _devPc = new(() => FixtureDumps.Load(FixtureDumps.DevPc));

    private static Device Uhd750() => FixtureDumps.DeviceWithHardwareId(_devPc.Value, Subsys);

    private static DriverCandidate Catalog(string version, string date, string id = Subsys) => new()
    {
        Source = "Microsoft Update Catalog",
        Id = "6f1c4a2e-0000-4000-8000-000000000001",
        Title = $"Intel Corporation Display Driver Update ({version})",
        Version = DriverVersion.ParseOrNull(version)!.Value,
        Date = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture),
        Architectures = ["amd64"],
        MinOsBuild = 22000,
        HardwareIds = [id],
        SizeBytes = 550_502_400,
    };

    private static (GpuDriverOffer Offer, GpuUpdateState State)? From(Device device, params DriverCandidate[] candidates) =>
        IntelOffer.From(DriverRanker.Check(device, _win11, candidates));

    [Fact]
    public void Fixture_Uhd750_IsAnIntelGpu()
    {
        var gpu = GpuDevices.From(Uhd750());

        Assert.Equal(GpuVendor.Intel, gpu!.Vendor);
        Assert.Equal("32.0.101.7085", gpu.Device.Driver!.Version);
    }

    [Fact]
    public void NewerCatalogDriver_IsAnUpdate_WithThePackageToInstall()
    {
        var (offer, state) = From(Uhd750(), Catalog("32.0.101.7088", "2026-06-16"))!.Value;

        Assert.Equal(GpuUpdateState.UpdateAvailable, state);
        Assert.Equal(GpuVendor.Intel, offer.Vendor);
        Assert.Equal(GpuChannel.Whql, offer.Channel);
        Assert.Equal("32.0.101.7088", offer.Version);
        Assert.Equal("Intel Corporation Display Driver Update (32.0.101.7088)", offer.Name);
        Assert.Equal(Subsys, offer.Package!.MatchedId);
        Assert.Null(offer.DownloadUrl);
        Assert.Equal("Microsoft Update Catalog", offer.DownloadFrom);
        Assert.Equal(550_502_400, offer.SizeBytes);
        Assert.True(offer.IsWhql);
    }

    [Fact]
    public void SameVersion_IsUpToDate_AndNothingToInstall()
    {
        var (offer, state) = From(Uhd750(), Catalog("32.0.101.7085", "2026-03-03"))!.Value;

        Assert.Equal(GpuUpdateState.UpToDate, state);
        Assert.Null(offer.Package);
        Assert.Equal("32.0.101.7085", offer.Version);
    }

    [Fact]
    public void OlderVersion_IsNeverOffered()
    {
        var (_, state) = From(Uhd750(), Catalog("32.0.101.6987", "2025-12-01"))!.Value;

        Assert.Equal(GpuUpdateState.UpToDate, state);
    }

    [Fact]
    public void UpToDate_ShowsTheNewestRefusedPackage()
    {
        var (offer, _) = From(Uhd750(), Catalog("32.0.101.6987", "2025-12-01"), Catalog("32.0.101.7085", "2026-03-03"))!.Value;

        Assert.Equal("32.0.101.7085", offer.Version);
    }

    [Fact]
    public void NewerGenericDriver_OverACardSpecificOne_IsNotOffered()
    {
        // The installed driver matched on the board's SUBSYS ID; a package that only lists a less specific hardware
        // ID would replace it with a generic one (the laptop maker case).
        var (offer, state) = From(Uhd750(), Catalog("32.0.101.7088", "2026-06-16", ClassCode))!.Value;

        Assert.Equal(GpuUpdateState.CardSpecificDriver, state);
        Assert.Null(offer.Package);
    }

    /// <summary>Intel's own list: the chip's ID, which Windows reports as a compatible ID.</summary>
    private static DriverCandidate Intel(string version, string id = @"PCI\VEN_8086&DEV_4C8A") => Catalog(version, "2026-12-04", id) with
    {
        Source = "Intel",
        Id = "934571",
        Title = "Intel® 11th - 14th Gen Processor Graphics",
        DateIsRelease = true,
        ExactIds = true,
        Download = new PackageDownload(new Uri("https://downloadmirror.intel.com/934571/gfx_win_101.7095.exe"), "gfx_win_101.7095.exe", null, null) { SignerOnly = true },
        ReleaseNotes = new Uri("https://www.intel.com/934571"),
    };

    [Fact]
    public void IntelsOwnGeneralDriver_DoesNotReplaceTheBoardsOne_AndTheCardSaysSo()
    {
        var (offer, state) = From(Uhd750(), Catalog("32.0.101.7085", "2026-03-03"), Intel("32.0.101.7095"))!.Value;

        Assert.Equal(GpuUpdateState.CardSpecificDriver, state);
        Assert.Equal("32.0.101.7095", offer.Version);
        Assert.Null(offer.Package);

        // The board's own newer driver is an update all the same, and an older general one is nothing to tell.
        Assert.Equal("32.0.101.7088", From(Uhd750(), Catalog("32.0.101.7088", "2026-06-16"), Intel("32.0.101.7095"))!.Value.Offer.Package!.Candidate.Version.ToString());
        Assert.Equal(GpuUpdateState.UpToDate, From(Uhd750(), Catalog("32.0.101.7085", "2026-03-03"), Intel("32.0.101.6000"))!.Value.State);
    }

    [Fact]
    public void IntelsOwnGeneralDriver_ReplacesAnOlderGeneralOne()
    {
        var device = Uhd750() with { Driver = Uhd750().Driver! with { MatchingDeviceId = @"PCI\VEN_8086&DEV_4C8A" } };

        var (offer, state) = From(device, Intel("32.0.101.7095"))!.Value;

        Assert.Equal(GpuUpdateState.UpdateAvailable, state);
        Assert.Equal("Intel® 11th - 14th Gen Processor Graphics 32.0.101.7095", offer.Name);
        Assert.Equal("Intel", offer.DownloadFrom);
        Assert.Equal(new Uri("https://www.intel.com/934571"), offer.ReleaseNotesUrl);
    }

    [Fact]
    public void WithoutADriver_TheBoardsOneComesFirst_ThenIntelsOwn()
    {
        var device = Uhd750() with { Driver = null, ProblemCode = 28 };

        Assert.Equal("Microsoft Update Catalog", From(device, Catalog("31.0.101.4502", "2023-06-15"), Intel("32.0.101.7095"))!.Value.Offer.DownloadFrom);
        Assert.Equal((GpuUpdateState.NotInstalled, "Intel"), (From(device, Intel("32.0.101.7095"))!.Value.State, From(device, Intel("32.0.101.7095"))!.Value.Offer.DownloadFrom));
    }

    [Fact]
    public void OlderGenericDriver_IsJustUpToDate()
    {
        // Refused as a less specific match too (the ranking checks the match first), but it isn't newer at all.
        var (_, state) = From(Uhd750(), Catalog("32.0.101.6987", "2025-12-01", ClassCode))!.Value;

        Assert.Equal(GpuUpdateState.UpToDate, state);
    }

    [Fact]
    public void DriverFromAnotherProvider_IsNotReplaced()
    {
        var device = Uhd750() with { Driver = Uhd750().Driver! with { Provider = "Contoso Laptops" } };

        var (_, state) = From(device, Catalog("32.0.101.7088", "2026-06-16"))!.Value;

        Assert.Equal(GpuUpdateState.NoVendorDriver, state);
    }

    [Fact]
    public void BasicDisplayDriver_IsAnInstall()
    {
        var device = Uhd750() with
        {
            Driver = new InstalledDriver { Provider = "Microsoft", Version = "10.0.26100.1", MatchingDeviceId = @"PCI\CC_0300" },
        };

        var (offer, state) = From(device, Catalog("32.0.101.7088", "2026-06-16"))!.Value;

        Assert.Equal(GpuUpdateState.NotInstalled, state);
        Assert.NotNull(offer.Package);
    }

    [Fact]
    public void NoFittingPackage_IsNoOffer()
    {
        var wrongArch = Catalog("32.0.101.7088", "2026-06-16") with { Architectures = ["arm64"] };

        Assert.Null(From(Uhd750(), wrongArch));
        Assert.Null(From(Uhd750()));
    }
}
