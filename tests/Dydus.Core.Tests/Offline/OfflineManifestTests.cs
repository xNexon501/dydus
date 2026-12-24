using Dydus.Core.Drivers;
using Dydus.Core.Offline;

namespace Dydus.Core.Tests.Offline;

public class OfflineManifestTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static DriverCandidate Candidate(PackageDownload? download = null) => new()
    {
        Source = "Microsoft Update Catalog",
        Id = "3f2b0c1e-0000-4000-8000-000000000001",
        Title = "Intel - Net - 23.5.0.3",
        Version = new DriverVersion(23, 5, 0, 3),
        Date = new DateOnly(2026, 10, 2),
        Provider = "Intel",
        Class = "Net",
        Architectures = ["amd64"],
        MinOsBuild = 19041,
        HardwareIds = [@"PCI\VEN_8086&DEV_2723"],
        SizeBytes = 12_345,
        Download = download,
    };

    private static OfflineManifest Manifest(params OfflinePackage[] packages) => new()
    {
        SchemaVersion = 1,
        CreatedUtc = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero),
        ToolVersion = "0.3.0",
        ListCreatedUtc = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero),
        Packages = packages,
    };

    private static OfflinePackage Package(string folder = "packages/1", string file = "netwtw.cab", OfflinePackageKind kind = OfflinePackageKind.Cab) => new()
    {
        Kind = kind,
        Folder = folder,
        Files = [new OfflineFile(file, Hash, 12_345)],
        DeviceName = "Intel(R) Wi-Fi 6 AX200 160MHz",
        NetworkAdapter = true,
        Candidate = OfflineCandidate.From(Candidate()),
    };

    private static OfflinePackage MakerPackage() => Package(kind: OfflinePackageKind.Folder) with
    {
        Candidate = OfflineCandidate.From(Candidate(new PackageDownload(new Uri("https://downloads.dell.com/FOLDER1/Network_Driver.EXE"), "Network_Driver.EXE", null, null))),
    };

    [Fact]
    public void RoundTrip_KeepsPackagesAndCandidate()
    {
        var manifest = Manifest(Package());

        var copy = OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(manifest));

        var package = Assert.Single(copy.Packages);
        Assert.Equal(OfflinePackageKind.Cab, package.Kind);
        Assert.Equal("packages/1", package.Folder);
        Assert.Equal(manifest.Packages[0].Files, package.Files);
        Assert.True(package.NetworkAdapter);
        Assert.Equal(manifest.ListCreatedUtc, copy.ListCreatedUtc);
        var candidate = package.Candidate.ToCandidate();
        Assert.Equal(new DriverVersion(23, 5, 0, 3), candidate.Version);
        Assert.Equal(new DateOnly(2026, 10, 2), candidate.Date);
        Assert.Equal([@"PCI\VEN_8086&DEV_2723"], candidate.HardwareIds);
        Assert.Null(candidate.Download);
    }

    [Fact]
    public void Serialize_WritesKindAsTextAndIdsReadable()
    {
        string json = OfflineManifestSerializer.Serialize(Manifest(Package()));

        Assert.Contains("\"kind\": \"Cab\"", json, StringComparison.Ordinal);
        Assert.Contains(@"PCI\\VEN_8086&DEV_2723", json, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', json);
    }

    [Fact]
    public void MakerDownload_ComesBackAsADownloadWithoutHashes()
    {
        var download = new PackageDownload(new Uri("https://downloads.dell.com/FOLDER1/Network_Driver.EXE"), "Network_Driver.EXE", new byte[32], null);
        var offline = OfflineCandidate.From(Candidate(download));

        var back = offline.ToCandidate();

        Assert.NotNull(back.Download);
        Assert.Equal(download.Url, back.Download.Url);
        Assert.Equal("Network_Driver.EXE", back.Download.FileName);
        Assert.Null(back.Download.Sha256);
    }

    [Theory]
    [InlineData("netwtw.cab")]
    [InlineData("Drivers/Win10/x64/e1d68x64.inf")]
    [InlineData("Production/Windows10-x64/WiFi (AX) [v2]/a&b-1.sys")]
    public void SafeRelativePath_AcceptsPlainNames(string path) =>
        Assert.True(OfflineManifestSerializer.IsSafeRelativePath(path));

    [Theory]
    [InlineData("")]
    [InlineData("../evil.cab")]
    [InlineData("a/../../evil.cab")]
    [InlineData("./a.cab")]
    [InlineData("/a.cab")]
    [InlineData("a//b.cab")]
    [InlineData(@"C:\Windows\a.cab")]
    [InlineData(@"a\b.cab")]
    [InlineData("C:a.cab")]
    [InlineData("a.cab:stream")]
    [InlineData("a.cab.")]
    [InlineData("a.cab ")]
    [InlineData(" a.cab")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("dir/COM1.inf")]
    [InlineData("LPT9")]
    [InlineData("a?.cab")]
    [InlineData("a*.cab")]
    [InlineData("a\u0001.cab")]
    public void SafeRelativePath_RefusesPathsThatLeaveTheFolderOrMeanSomethingElse(string path) =>
        Assert.False(OfflineManifestSerializer.IsSafeRelativePath(path));

    [Fact]
    public void SafeRelativePath_RefusesOverlongPaths() =>
        Assert.False(OfflineManifestSerializer.IsSafeRelativePath(new string('a', 201)));

    [Fact]
    public void Deserialize_RefusesAPackageFolderOutsideTheFolder()
    {
        string json = OfflineManifestSerializer.Serialize(Manifest(Package(folder: "../outside")));

        var ex = Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(json));
        Assert.Contains("../outside", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Deserialize_RefusesAFileOutsideItsPackage()
    {
        string json = OfflineManifestSerializer.Serialize(Manifest(Package(file: "../../Windows/evil.sys")));

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(json));
    }

    [Fact]
    public void Deserialize_RefusesTwoPackagesInOneFolder()
    {
        string json = OfflineManifestSerializer.Serialize(Manifest(Package(), Package(folder: "PACKAGES/1")));

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(json));
    }

    [Fact]
    public void Deserialize_RefusesACabPackageWithMoreThanOneFile()
    {
        var package = Package() with { Files = [new OfflineFile("a.cab", Hash, 1), new OfflineFile("b.cab", Hash, 1)] };

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(Manifest(package))));
    }

    [Fact]
    public void Deserialize_AcceptsAFolderPackageWithManyFiles()
    {
        var package = MakerPackage() with
        {
            Files = [new OfflineFile("Drivers/a.inf", Hash, 1), new OfflineFile("Drivers/a.cat", Hash, 1), new OfflineFile("Drivers/a.sys", Hash, 1)],
        };

        var copy = OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(Manifest(package)));

        Assert.Equal(3, Assert.Single(copy.Packages).Files.Count);
    }

    [Fact]
    public void Deserialize_RefusesACabPackageWithADownloadAddress()
    {
        var package = MakerPackage() with { Kind = OfflinePackageKind.Cab };

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(Manifest(package))));
    }

    [Fact]
    public void Deserialize_RefusesAFolderPackageWithoutItsMakersDownload()
    {
        var package = Package(kind: OfflinePackageKind.Folder);

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(Manifest(package))));
    }

    [Fact]
    public void Validate_RefusesAFileWhosePathWithItsFolderIsTooLong()
    {
        // Each part alone is fine; together with "packages/1/" the path passes 200 characters.
        string path = new string('a', 100) + "/" + new string('b', 95);
        var package = Package(file: path);

        Assert.True(OfflineManifestSerializer.IsSafeRelativePath(path));
        Assert.False(OfflineManifestSerializer.IsSafePackageFile("packages/1", path));
        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Validate(Manifest(package)));
    }

    [Theory]
    [InlineData("0123")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("g123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void Deserialize_RefusesABadHash(string hash)
    {
        var package = Package() with { Files = [new OfflineFile("a.cab", hash, 1)] };

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(Manifest(package))));
    }

    [Fact]
    public void Deserialize_RefusesANegativeSize()
    {
        var package = Package() with { Files = [new OfflineFile("a.cab", Hash, -1)] };

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(Manifest(package))));
    }

    [Fact]
    public void Deserialize_RefusesAnUnreadableVersion()
    {
        var package = Package() with { Candidate = OfflineCandidate.From(Candidate()) with { Version = "not a version" } };

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(Manifest(package))));
    }

    [Fact]
    public void Deserialize_RefusesAPlainHttpMakerDownload()
    {
        var package = Package() with { Candidate = OfflineCandidate.From(Candidate()) with { DownloadUrl = "http://downloads.dell.com/a.exe", DownloadFileName = "a.exe" } };

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(OfflineManifestSerializer.Serialize(Manifest(package))));
    }

    [Fact]
    public void Deserialize_RefusesAnotherSchemaVersion()
    {
        string json = OfflineManifestSerializer.Serialize(Manifest(Package()) with { SchemaVersion = OfflineManifest.CurrentSchemaVersion + 1 });

        var ex = Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(json));
        Assert.Contains("same DYDUŚ version", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{\"schemaVersion\":1}")]
    public void Deserialize_RefusesWhatIsNotAManifest(string json) =>
        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(json));

    [Fact]
    public void Deserialize_RefusesUnknownKind()
    {
        string json = OfflineManifestSerializer.Serialize(Manifest(Package())).Replace("\"Cab\"", "\"Exe\"", StringComparison.Ordinal);

        Assert.Throws<InvalidDataException>(() => OfflineManifestSerializer.Deserialize(json));
    }
}
