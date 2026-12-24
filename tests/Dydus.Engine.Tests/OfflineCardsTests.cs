using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Offline;

namespace Dydus.Engine.Tests;

/// <summary>Graphics cards of a saved list and of an offline folder, without files and without the makers' servers.</summary>
public class OfflineCardsTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string AmdId = @"PCI\VEN_1002&DEV_73BF&SUBSYS_0E3A1002&REV_C1";
    private const string IntelId = @"PCI\VEN_8086&DEV_4C8A&SUBSYS_D0001458&REV_04";
    private const string NvidiaId = @"PCI\VEN_10DE&DEV_2684&SUBSYS_16F110DE&REV_A1";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26200);

    private static readonly GpuDriverOffer _amd = new()
    {
        Vendor = GpuVendor.Amd,
        Channel = GpuChannel.Recommended,
        Title = "AMD Software: Adrenalin Edition 26.11.2",
        Version = "26.11.2",
        InternalBuild = "25.10.45.29-261112a-206089C-AMD-Software-Adrenalin-Edition",
        Date = new DateOnly(2026, 11, 20),
        DownloadUrl = new Uri("https://drivers.amd.com/drivers/amd-26.11.2.exe"),
    };

    private static GpuDevice Gpu(string id, string provider, string version = "32.0.0.1", string instance = "1") => GpuDevices.From(new Device
    {
        InstanceId = $@"{id}\{instance}",
        FriendlyName = "GPU " + instance,
        ClassName = "Display",
        HardwareIds = [id],
        Driver = new InstalledDriver { Provider = provider, Version = version, Date = new DateOnly(2025, 1, 1), MatchingDeviceId = id },
    })!;

    private static HardwareDump List(GraphicsFacts? facts, params GpuDevice[] cards) => new()
    {
        CreatedUtc = DateTimeOffset.UnixEpoch,
        ToolVersion = "0.9.1",
        System = new SystemInfo { OsVersion = "10.0.26200", OsBuild = 26200, Architecture = "amd64" },
        Devices = [.. cards.Select(c => c.Device)],
        Graphics = facts,
    };

    private static IReadOnlyList<GpuCheck> CheckFolder(GpuDevice card, GpuDriverOffer? offer, string? installedBuild = null, params DriverCandidate[] packages) =>
        GpuChecker.CheckFolder([card], _ => offer, packages, _win11, history: null, _ => new(installedBuild, "26.10.1"));

    [Theory]
    [InlineData("25.10.40.10-260901a", GpuUpdateState.UpdateAvailable)]
    [InlineData("25.10.45.29-261112a", GpuUpdateState.UpToDate)]
    [InlineData("25.20.01.01-261201a", GpuUpdateState.UpToDate)]
    [InlineData(null, GpuUpdateState.Unknown)]
    public void AnAmdCard_IsComparedByTheReleaseInItsDriver(string? installed, GpuUpdateState expected)
    {
        var check = Assert.Single(CheckFolder(Gpu(AmdId, "Advanced Micro Devices, Inc."), _amd, installed));

        Assert.Equal(expected, check.State);
        Assert.Equal("26.10.1", check.AmdVersion);
        Assert.Equal(installed, check.AmdReleaseVersion);
    }

    [Fact]
    public void ALaptopMakersDriver_StaysAlsoWithAFolder() =>
        Assert.False(Assert.Single(CheckFolder(Gpu(AmdId, "Dell"), _amd, "25.10.40.10-260901a")).HasUpdate);

    [Fact]
    public void AnIntelCard_GetsTheFoldersCatalogPackage()
    {
        var package = new DriverCandidate
        {
            Source = "Microsoft Update Catalog",
            Id = "3f2b0c1e-0000-4000-8000-000000000001",
            Title = "Intel Corporation Display Driver Update (32.0.101.7088)",
            Version = new DriverVersion(32, 0, 101, 7088),
            Date = new DateOnly(2026, 5, 1),
            Architectures = ["amd64"],
            MinOsBuild = 19041,
            HardwareIds = [IntelId],
        };

        var check = Assert.Single(CheckFolder(Gpu(IntelId, "Intel Corporation", "32.0.101.7000"), offer: null, null, package));

        Assert.True(check.HasUpdate);
        Assert.Same(package, check.Offer!.Package!.Candidate);
    }

    [Fact]
    public void ACardWithNothingInTheFolder_IsNotCheckedAndNotUpToDate()
    {
        var check = Assert.Single(CheckFolder(Gpu(IntelId, "Intel Corporation"), offer: null));

        Assert.True(check.NotChecked);
        Assert.Null(check.State);
    }

    /// <summary>The way back in the History tab: the folder's release is an update again, and its row says that it was rolled back.</summary>
    [Fact]
    public void ACardThatWasRolledBack_IsComparedAgain()
    {
        var offer = _amd with { Vendor = GpuVendor.Nvidia, Channel = GpuChannel.GameReady, Title = "GeForce Game Ready Driver", Version = "621.47", InternalBuild = null, DownloadUrl = new Uri("https://us.download.nvidia.com/a.exe") };
        var check = Assert.Single(CheckFolder(Gpu(NvidiaId, "NVIDIA", "32.0.16.2147"), offer));
        var before = Gpu(NvidiaId, "NVIDIA", "32.0.15.6636").Device;
        var history = InstallHistory.Empty;
        var entry = new HistoryEntry("2", DateTimeOffset.UnixEpoch, before.InstanceId, "GPU", NvidiaId, new HistoryDriver("32.0.16.2147", null, null, null), new HistoryDriver("32.0.15.6636", null, "NVIDIA", null), null, Rollback.SourcePrefix + "1", InstallResult.RolledBack, null, null);

        var after = Assert.Single(GpuChecker.AfterRun([check], [], [entry], [before], history));

        Assert.False(check.HasUpdate);
        Assert.True(after.HasUpdate);
    }

    /// <summary>Also proves that no maker is asked: there is no network in these tests.</summary>
    [Fact]
    public async Task AListFromBeforeTheCards_HasToBeSavedAgain()
    {
        var list = List(null, Gpu(NvidiaId, "NVIDIA"), Gpu(AmdId, "Advanced Micro Devices, Inc."));

        var checks = await GpuChecker.CheckListAsync(list, new GpuChannels(), null, TestContext.Current.CancellationToken);

        Assert.True(GpuChecker.NeedsNewList(list));
        Assert.Equal(2, checks.Count);
        Assert.All(checks, c => Assert.True(c is { NotChecked: true, HasUpdate: false }));
        Assert.False(GpuChecker.NeedsNewList(list with { Graphics = new GraphicsFacts { Laptop = false } }));
        Assert.False(GpuChecker.NeedsNewList(List(null, Gpu(IntelId, "Intel Corporation"))));
        Assert.False(GpuChecker.NeedsNewList(List(null)));
    }

    [Fact]
    public void CardsWithOneInstaller_ShareTheDownloadAndTheEntry()
    {
        var (one, two) = (Gpu(NvidiaId, "NVIDIA"), Gpu(@"PCI\VEN_10DE&DEV_2704&SUBSYS_00001043&REV_A1", "NVIDIA", instance: "2"));
        var offer = _amd with { Vendor = GpuVendor.Nvidia, Channel = GpuChannel.GameReady, Version = "621.47", InternalBuild = null, DownloadUrl = new Uri("https://us.download.nvidia.com/a.exe") };
        GpuCheck Check(GpuDevice card, GpuDriverOffer from) => new(card, from.Channel, from, GpuUpdateState.UpdateAvailable, null, null);

        var wanted = OfflineCards.ByInstaller([(4, Check(one, offer)), (5, Check(Gpu(AmdId, "AMD"), _amd)), (6, Check(two, offer with { Title = "The same file" }))]);

        Assert.Equal([[4, 6], [5]], wanted.Select(w => w.Cards.Select(c => c.Index)));
        var saved = OfflineCard.From(offer, one, "packages/1", [new OfflineFile("a.exe", Hash, 1)]);
        Assert.True(OfflineCards.IsSame(saved, offer));
        Assert.False(OfflineCards.IsSame(saved, offer with { Version = "621.50" }));
        Assert.Null(OfflineCards.WithCards(saved, [one]));
        var both = OfflineCards.WithCards(saved, [one, two]);
        Assert.True(both!.IsFor(one) && both.IsFor(two));
    }

    [Fact]
    public void ACardWithoutItsMakersDriver_IsNotNamedAfterWindowsBasicOne()
    {
        Assert.Equal("NVIDIA", OfflineCards.NameOf(Gpu(NvidiaId, "Microsoft")));
        Assert.Equal("GPU 1", OfflineCards.NameOf(Gpu(NvidiaId, "NVIDIA")));
    }
}
