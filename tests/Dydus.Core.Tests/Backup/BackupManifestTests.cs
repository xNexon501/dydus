using Dydus.Core.Backup;
using Dydus.Core.Drivers;
using Dydus.Core.Offline;

namespace Dydus.Core.Tests.Backup;

public class BackupManifestTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static BackupPackage Package(string folder = "packages/1", string inf = "rt68cx21x64.inf", params BackupAddon[] addons) => new()
    {
        Folder = folder,
        Inf = inf,
        Files = [new OfflineFile("rt68cx21x64.inf", Hash, 1000), new OfflineFile("rt68cx21x64.cat", Hash, 2000)],
        DeviceName = "Realtek Gaming 2.5GbE Family Controller",
        NetworkAdapter = true,
        Candidate = OfflineCandidate.From(new DriverCandidate
        {
            Source = "Driver backup",
            Id = "packages/1",
            Title = "rt68cx21x64.inf",
            Version = new DriverVersion(1168, 28, 1224, 2025),
            Date = new DateOnly(2025, 12, 24),
            Provider = "Realtek",
            Architectures = ["amd64"],
            MinOsBuild = 19041,
            HardwareIds = [@"PCI\VEN_10EC&DEV_8125"],
        }),
        Addons = addons,
    };

    private static BackupAddon Addon(string folder = "packages/2", string file = "ext.inf") =>
        new() { Folder = folder, Inf = "ext.inf", Files = [new OfflineFile(file, Hash, 10)] };

    private static BackupManifest Manifest(params BackupPackage[] packages) => new()
    {
        Kind = BackupManifest.BackupKind,
        CreatedUtc = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero),
        ToolVersion = "0.4.0",
        PcModel = "Gigabyte Z590 D",
        Packages = packages,
    };

    [Fact]
    public void RoundTrip_KeepsPackagesAndAddons()
    {
        var copy = BackupManifestSerializer.Deserialize(BackupManifestSerializer.Serialize(Manifest(Package(addons: Addon()))));

        var package = Assert.Single(copy.Packages);
        Assert.Equal("rt68cx21x64.inf", package.Inf);
        Assert.Equal(2, package.Files.Count);
        Assert.True(package.NetworkAdapter);
        Assert.Equal(new DriverVersion(1168, 28, 1224, 2025), package.Candidate.ToCandidate().Version);
        Assert.Equal("packages/2", Assert.Single(package.Addons).Folder);
        Assert.Equal("Gigabyte Z590 D", copy.PcModel);
    }

    [Fact]
    public void FolderForAPcWithoutInternet_IsNotABackup()
    {
        string json = OfflineManifestSerializer.Serialize(new OfflineManifest
        {
            SchemaVersion = 1,
            CreatedUtc = DateTimeOffset.UnixEpoch,
            ToolVersion = "0.3.0",
            ListCreatedUtc = DateTimeOffset.UnixEpoch,
            Packages = [],
        });

        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Deserialize(json));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("not json")]
    public void UnusableText_IsRefused(string json) =>
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Deserialize(json));

    [Fact]
    public void OtherVersionOrKind_IsRefused()
    {
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Deserialize(BackupManifestSerializer.Serialize(Manifest() with { SchemaVersion = 2 })));
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Deserialize(BackupManifestSerializer.Serialize(Manifest() with { Kind = "other" })));
    }

    [Fact]
    public void UnsafeFoldersAndFiles_AreRefused()
    {
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(Manifest(Package("../outside"))));
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(Manifest(Package(), Package())));
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(Manifest(Package(addons: Addon("packages/1")))));
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(Manifest(Package(addons: Addon(file: "../ext.inf")))));
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(Manifest(Package() with { Files = [new OfflineFile("rt68cx21x64.inf", "xyz", 1)] })));
    }

    [Fact]
    public void InfThatIsNotInThePackage_IsRefused()
    {
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(Manifest(Package(inf: "other.inf"))));
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(Manifest(Package(inf: "rt68cx21x64.cat"))));
        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(Manifest(Package(addons: Addon(file: "x.sys")))));
    }

    [Fact]
    public void PackageWithADownload_IsRefused()
    {
        var package = Package();

        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(
            Manifest(package with { Candidate = package.Candidate with { DownloadUrl = "https://example.com/a.exe", DownloadFileName = "a.exe" } })));
    }

    [Fact]
    public void TooManyPackages_CountsAddonsToo()
    {
        var addons = Enumerable.Range(2, OfflineManifestSerializer.MaxPackages).Select(i => Addon($"packages/{i}")).ToArray();

        Assert.Throws<InvalidDataException>(() => BackupManifestSerializer.Validate(Manifest(Package(addons: addons))));
        BackupManifestSerializer.Validate(Manifest(Package(addons: addons[1..])));
    }

    [Fact]
    public void FolderName_IsNumberedWithinADay()
    {
        var date = new DateOnly(2026, 12, 11);

        Assert.Equal("DYDUS-backup-2026-12-11", BackupFolder.Name(date));
        Assert.Equal("DYDUS-backup-2026-12-11-2", BackupFolder.Name(date, 2));
    }
}
