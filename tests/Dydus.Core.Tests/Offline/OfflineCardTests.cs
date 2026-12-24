using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Offline;

namespace Dydus.Core.Tests.Offline;

public class OfflineCardTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string CardId = @"PCI\VEN_10DE&DEV_2684&SUBSYS_16F110DE&REV_A1";

    private static readonly GpuDriverOffer _nvidia = new()
    {
        Vendor = GpuVendor.Nvidia,
        Channel = GpuChannel.GameReady,
        Title = "GeForce Game Ready Driver",
        Version = "621.47",
        Date = new DateOnly(2026, 12, 1),
        DownloadUrl = new Uri("https://us.download.nvidia.com/Windows/621.47/621.47-desktop.exe"),
        ReleaseNotesUrl = new Uri("https://us.download.nvidia.com/Windows/621.47/notes.pdf"),
        SizeBytes = 900,
        IsWhql = true,
    };

    private static readonly GpuDriverOffer _amd = new()
    {
        Vendor = GpuVendor.Amd,
        Channel = GpuChannel.Recommended,
        Title = "AMD Software: Adrenalin Edition 26.11.2",
        Version = "26.11.2",
        InternalBuild = "25.10.45.29-261112a-206089C-AMD-Software-Adrenalin-Edition",
        Date = new DateOnly(2026, 11, 20),
        DownloadUrl = new Uri("https://drivers.amd.com/drivers/whql-amd-software-26.11.2.exe"),
    };

    private static GpuDevice Gpu(string id = CardId) => GpuDevices.From(new Device
    {
        InstanceId = id + @"\4&1",
        FriendlyName = "NVIDIA GeForce RTX 4090",
        ClassName = "Display",
        HardwareIds = [id, id[..id.IndexOf("&SUBSYS", StringComparison.Ordinal)]],
    })!;

    private static OfflineCard Card(GpuDriverOffer? offer = null, string folder = "packages/3-Graphics-NVIDIA", string file = "621.47-desktop.exe") =>
        OfflineCard.From(offer ?? _nvidia, Gpu(), folder, [new OfflineFile(file, Hash, 900)]);

    private static OfflineManifest Manifest(params OfflineCard[] cards) => new()
    {
        SchemaVersion = OfflineManifest.SchemaVersionFor(cards),
        CreatedUtc = new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero),
        ToolVersion = "0.9.2",
        ListCreatedUtc = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero),
        Packages = [],
        Cards = cards,
    };

    private static OfflineManifest Again(OfflineManifest manifest) => OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(manifest));

    [Fact]
    public void RoundTrip_GivesTheMakersOfferBack()
    {
        var copy = Again(Manifest(Card(), Card(_amd, "packages/4-Graphics-AMD", "amd.exe")));

        Assert.Equal(_nvidia, copy.Cards[0].ToOffer());
        Assert.Equal(_amd with { SizeBytes = 900 }, copy.Cards[1].ToOffer());
        Assert.Equal(2, copy.Count);
    }

    /// <summary>A DYDUŚ from before the cards must still read a folder without any, and must refuse one it would only half understand.</summary>
    [Fact]
    public void OnlyAFolderWithACard_GetsTheNewVersion()
    {
        Assert.Equal(1, OfflineManifest.SchemaVersionFor([]));
        Assert.Equal(2, OfflineManifest.SchemaVersionFor([Card()]));
        Assert.Empty(Again(Manifest()).Cards);
        Assert.Empty(OfflineManifestSerializer.Deserialize("""
            {"schemaVersion":1,"createdUtc":"2026-12-11T10:00:00+00:00","toolVersion":"0.9.1","listCreatedUtc":"2026-12-11T09:00:00+00:00","packages":[]}
            """).Cards);
    }

    [Fact]
    public void IsFor_TheVeryBoardOnly()
    {
        var card = Card();

        Assert.True(card.IsFor(Gpu()));
        Assert.True(card.IsFor(Gpu(CardId.ToLowerInvariant().Replace("pci", "PCI", StringComparison.Ordinal).Replace("&subsys", "&SUBSYS", StringComparison.Ordinal))));
        Assert.False(card.IsFor(Gpu(@"PCI\VEN_10DE&DEV_2684&SUBSYS_00001043&REV_A1")));
        Assert.False(card.IsFor(Gpu(@"PCI\VEN_10DE&DEV_2685&SUBSYS_16F110DE&REV_A1")));
    }

    [Theory]
    [InlineData("GeForce Game Ready Driver", "GeForce Game Ready Driver 621.47")]
    [InlineData("GeForce Game Ready Driver 621.47", "GeForce Game Ready Driver 621.47")]
    [InlineData("GeForce Game Ready Driver 655.10 (621.47)", "NVIDIA graphics driver 621.47")]
    [InlineData("Line one\nline two", "NVIDIA graphics driver 621.47")]
    [InlineData("", "NVIDIA graphics driver 621.47")]
    public void TheTitle_NeverPromisesAnotherVersion(string title, string name) =>
        Assert.Equal(name, (Card() with { Title = title }).ToOffer().Name);

    [Fact]
    public void EverythingThatIsNotOneInstallerOfAKnownMaker_IsRefused()
    {
        var card = Card();
        OfflineCard[] bad =
        [
            card with { Files = [new OfflineFile("setup.cmd", Hash, 900)] },
            card with { Files = [.. card.Files, new OfflineFile("version.dll", Hash, 900)] },
            card with { Files = [new OfflineFile("../setup.exe", Hash, 900)] },
            card with { Files = [new OfflineFile("setup.exe", "0", 900)] },
            card with { CardIds = [] },
            card with { Folder = "../elsewhere" },
            card with { DownloadUrl = "http://us.download.nvidia.com/a.exe" },
            card with { Date = "yesterday" },
            card with { Version = "newest" },
            card with { Channel = GpuChannel.Recommended },
            card with { Vendor = GpuVendor.Intel, Channel = GpuChannel.Whql },
            card with { Vendor = (GpuVendor)9 },
            Card(_amd with { InternalBuild = null }),
        ];

        Assert.All(bad, b => Assert.Throws<InvalidDataException>(() => Again(Manifest(b))));
        Assert.Throws<InvalidDataException>(() => Again(Manifest(card, card)));
    }

    [Fact]
    public void ACardInTheFolderOfAPackage_IsRefused()
    {
        var package = new OfflinePackage
        {
            Kind = OfflinePackageKind.Cab,
            Folder = "packages/3-Graphics-NVIDIA",
            Files = [new OfflineFile("a.cab", Hash, 1)],
            DeviceName = "Wi-Fi",
            Candidate = OfflineCandidate.From(new DriverCandidate { Source = "Microsoft Update Catalog", Id = "1", Title = "Wi-Fi", Version = new DriverVersion(1, 0, 0, 0), Date = new DateOnly(2026, 1, 1) }),
        };

        Assert.Throws<InvalidDataException>(() => Again(Manifest(Card()) with { Packages = [package] }));
    }

    [Fact]
    public void Anonymize_KeepsTheReleaseWithItsCard()
    {
        var device = Gpu().Device;
        var list = new HardwareDump
        {
            CreatedUtc = DateTimeOffset.UnixEpoch,
            ToolVersion = "0.9.2",
            System = new SystemInfo { OsVersion = "10.0.26200", OsBuild = 26200, Architecture = "amd64" },
            Devices = [device],
            Graphics = new GraphicsFacts { Laptop = true, Amd = [new AmdInstalled(device.InstanceId, _amd.InternalBuild, "26.11.2")] },
        };

        var copy = DumpSerializer.Deserialize(DumpSerializer.Serialize(DumpAnonymizer.Anonymize(list)));

        Assert.NotEqual(device.InstanceId, copy.Devices[0].InstanceId);
        Assert.True(copy.Graphics!.Laptop);
        Assert.Equal("26.11.2", copy.Graphics.AmdOf(copy.Devices[0].InstanceId)?.Version);
        Assert.Null(copy.Graphics.AmdOf(device.InstanceId));
    }
}
