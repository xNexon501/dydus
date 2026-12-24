using System.Security.Cryptography;
using System.Text;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Offline;
using Dydus.Windows.Trust;

namespace Dydus.Engine.Tests;

public sealed class OfflineDriversTests : IDisposable
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26100);
    private static readonly DateTimeOffset _listCreated = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

    private readonly string _root;

    /// <summary>
    /// WHY the whole class needs Windows: the folder on the stick is written as the logged-on user (a Windows token),
    /// and its paths follow Windows rules. The skip comes first, so a skipped test leaves no temporary folder.
    /// </summary>
    public OfflineDriversTests()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The offline folder is written through the Windows user token.");
        _root = Directory.CreateTempSubdirectory("dydus-offline-test-").FullName;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static Device Wifi(string version = "22.0.0.1") => new()
    {
        InstanceId = @"PCI\VEN_8086&DEV_2723&SUBSYS_00848086&REV_1A\4&2A5B4E8B&0&00E4",
        FriendlyName = "Intel(R) Wi-Fi 6 AX200 160MHz",
        ClassGuid = RealtekLan.NetClass,
        ClassName = "Net",
        HardwareIds = [@"PCI\VEN_8086&DEV_2723&SUBSYS_00848086&REV_1A", @"PCI\VEN_8086&DEV_2723"],
        CompatibleIds = [@"PCI\CC_028000"],
        Driver = new InstalledDriver { Version = version, Date = new DateOnly(2024, 1, 1), InfPath = "oem12.inf", MatchingDeviceId = @"PCI\VEN_8086&DEV_2723" },
    };

    private static Device Audio() => new()
    {
        InstanceId = @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897\4&1",
        FriendlyName = "Realtek Audio",
        ClassName = "MEDIA",
        HardwareIds = [@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897"],
        Driver = new InstalledDriver { Version = "6.0.9000.1", Date = new DateOnly(2024, 1, 1), InfPath = "oem3.inf", MatchingDeviceId = @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897" },
    };

    private static DriverCandidate WifiCandidate(string version = "23.5.0.3") => new()
    {
        Source = "Microsoft Update Catalog",
        Id = "3f2b0c1e-0000-4000-8000-000000000001",
        Title = "Intel - Net - " + version,
        Version = DriverVersion.ParseOrNull(version)!.Value,
        Date = new DateOnly(2026, 10, 2),
        Architectures = ["amd64"],
        MinOsBuild = 19041,
        HardwareIds = [@"PCI\VEN_8086&DEV_2723"],
    };

    private static HardwareDump List() => new()
    {
        CreatedUtc = _listCreated,
        ToolVersion = "0.3.0",
        System = new SystemInfo { OsVersion = "10.0.26100", OsBuild = 26100, Architecture = "amd64" },
        Devices = [Wifi()],
    };

    private static DeviceUpdateCheck PlanItem(Device device, DriverCandidate candidate) =>
        DriverRanker.Check(device, _win11, [candidate]);

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private string SourceFile(string name, string text)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        string path = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private string Folder() => Directory.CreateDirectory(Path.Combine(_root, OfflineFolder.Name)).FullName;

    [Theory]
    [InlineData(@"E:\", @"E:\DYDUS-offline")]
    [InlineData(@"E:\Drivers", @"E:\Drivers\DYDUS-offline")]
    [InlineData(@"E:\DYDUS-offline", @"E:\DYDUS-offline")]
    [InlineData(@"E:\dydus-OFFLINE\", @"E:\dydus-OFFLINE")]
    public void Resolve_UsesThePickedOfflineFolderOrMakesOneInside(string picked, string expected) =>
        Assert.Equal(expected, OfflineDrivers.Resolve(picked));

    [Fact]
    public void WritePackage_CopiesFilesWithHashesIntoTheNextNumberedFolder()
    {
        string folder = Folder();
        byte[] content = Encoding.UTF8.GetBytes("a cab");
        string cab = SourceFile("netwtw.cab", "a cab");
        var packages = new List<OfflinePackage>();
        var item = PlanItem(Wifi(), WifiCandidate());

        var first = OfflineDrivers.WritePackage(folder, packages, OfflinePackageKind.Cab, [(cab, "netwtw.cab")], item, TestContext.Current.CancellationToken);
        packages.Add(first);
        var second = OfflineDrivers.WritePackage(folder, packages, OfflinePackageKind.Cab, [(cab, "netwtw.cab")], item, TestContext.Current.CancellationToken);

        Assert.Equal("packages/1-Network-Intel-Wi-Fi-6-AX200-160MHz", first.Folder);
        Assert.Equal("packages/2-Network-Intel-Wi-Fi-6-AX200-160MHz", second.Folder);
        Assert.Equal([new OfflineFile("netwtw.cab", Sha256(content), content.Length)], first.Files);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(folder, "packages", "1-Network-Intel-Wi-Fi-6-AX200-160MHz", "netwtw.cab")));
        Assert.True(first.NetworkAdapter);
        Assert.Equal("Intel(R) Wi-Fi 6 AX200 160MHz", first.DeviceName);
    }

    /// <summary>"1": the names up to 0.9.1.</summary>
    [Theory]
    [InlineData("1")]
    [InlineData("1-Something-else")]
    public void WritePackage_SkipsALeftoverFolderOfAStoppedRun(string leftover)
    {
        string folder = Folder();
        Directory.CreateDirectory(Path.Combine(folder, "packages", leftover));
        string cab = SourceFile("netwtw.cab", "a cab");

        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);

        Assert.Equal(2, PackageFolderName.NumberOf(package.Folder));
    }

    [Fact]
    public void WritePackage_RefusesANameTheManifestWouldRefuseAndWritesNothing()
    {
        string folder = Folder();
        string file = SourceFile("long.inf", "inf");
        string tooLong = new string('a', 100) + "/" + new string('b', 95);

        Assert.Throws<PackageVerificationException>(() => OfflineDrivers.WritePackage(
            folder, [], OfflinePackageKind.Folder, [(file, tooLong)], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(Path.Combine(folder, "packages")));
    }

    [Fact]
    public void HasPackage_MatchesTheSameCatalogPackageOnly()
    {
        string folder = Folder();
        string cab = SourceFile("netwtw.cab", "a cab");
        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);
        OfflineDrivers.WriteManifest(folder, List(), [package]);
        var manifest = OfflineDrivers.ReadManifest(folder)!;

        Assert.True(OfflineDrivers.HasPackage(manifest, WifiCandidate()));
        Assert.False(OfflineDrivers.HasPackage(manifest, WifiCandidate("23.6.0.1")));
    }

    [Fact]
    public void WriteManifest_RefusesAManifestItsReaderWouldRefuse()
    {
        string folder = Folder();
        string cab = SourceFile("netwtw.cab", "a cab");
        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);

        Assert.Throws<InvalidDataException>(() => OfflineDrivers.WriteManifest(folder, List(), [package, package]));
        Assert.False(File.Exists(Path.Combine(folder, "manifest.json")));
    }

    [Fact]
    public void WritePackage_UnpackedPackageKeepsItsSubfolders()
    {
        string folder = Folder();
        string inf = SourceFile(@"Drivers\x64\netwtw.inf", "inf");
        string sys = SourceFile(@"Drivers\x64\netwtw.sys", "sys");

        var package = OfflineDrivers.WritePackage(
            folder, [], OfflinePackageKind.Folder, [(inf, "Drivers/x64/netwtw.inf"), (sys, "Drivers/x64/netwtw.sys")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);

        Assert.Equal(["Drivers/x64/netwtw.inf", "Drivers/x64/netwtw.sys"], package.Files.Select(f => f.Path));
        Assert.True(File.Exists(Path.Combine(folder, "packages", "1-Network-Intel-Wi-Fi-6-AX200-160MHz", "Drivers", "x64", "netwtw.sys")));
    }

    [Fact]
    public void WriteManifest_ThenCheck_OffersThePackageForTheDeviceAsItIsNow()
    {
        string folder = Folder();
        string cab = SourceFile("netwtw.cab", "a cab");
        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);
        OfflineDrivers.WriteManifest(folder, List(), [package]);

        // The PC without internet: the same card (its instance ID is not the anonymized one of the list) and audio.
        var check = OfflineDrivers.Check(folder, [Wifi(), Audio()], _win11);

        var wifi = Assert.Single(check.Run.Results, r => r.Status == DeviceStatus.UpdateAvailable);
        Assert.Equal(Wifi().InstanceId, wifi.Device.InstanceId);
        Assert.Equal(new DriverVersion(23, 5, 0, 3), wifi.Check!.Best!.Candidate.Version);
        Assert.Equal(package.Folder, check.Packages[wifi.Check.Best.Candidate].Folder);
        Assert.Equal(_listCreated, check.Manifest.ListCreatedUtc);
        Assert.False(File.Exists(Path.Combine(folder, "manifest.json.tmp")));
    }

    [Fact]
    public void Check_DeviceAlreadyAsNew_IsUpToDate()
    {
        string folder = Folder();
        string cab = SourceFile("netwtw.cab", "a cab");
        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);
        OfflineDrivers.WriteManifest(folder, List(), [package]);

        var check = OfflineDrivers.Check(folder, [Wifi("23.5.0.3")], _win11);

        Assert.Equal(UpdateStatus.UpToDate, Assert.Single(check.Run.Results).Check!.Status);
    }

    [Fact]
    public void Check_EmptyFolder_SaysNothingWasDownloaded()
    {
        var ex = Assert.Throws<InvalidDataException>(() => OfflineDrivers.Check(Folder(), [Wifi()], _win11));
        Assert.Contains("no downloaded drivers", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyToWork_CopiesAndChecksTheHash()
    {
        string folder = Folder();
        string cab = SourceFile("netwtw.cab", "a cab");
        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);
        OfflineDrivers.WriteManifest(folder, List(), [package]);
        var check = OfflineDrivers.Check(folder, [Wifi()], _win11);
        var item = check.Run.Results.Single().Check!;
        string work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;

        var fetched = await OfflineDrivers.CopyToWorkAsync(check, item, 0, 1, item.Best!, "test", work, null, TestContext.Current.CancellationToken);

        Assert.Equal(Path.Combine(work, "1", "copy", "netwtw.cab"), fetched.Cab);
        Assert.Equal("a cab", File.ReadAllText(fetched.Cab));
    }

    [Fact]
    public async Task CopyToWork_FileChangedOnTheStick_IsRefused()
    {
        string folder = Folder();
        string cab = SourceFile("netwtw.cab", "a cab");
        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);
        OfflineDrivers.WriteManifest(folder, List(), [package]);
        File.WriteAllText(Path.Combine(folder, "packages", "1-Network-Intel-Wi-Fi-6-AX200-160MHz", "netwtw.cab"), "b cab");
        var check = OfflineDrivers.Check(folder, [Wifi()], _win11);
        var item = check.Run.Results.Single().Check!;
        string work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;

        var ex = await Assert.ThrowsAsync<PackageVerificationException>(
            () => OfflineDrivers.CopyToWorkAsync(check, item, 0, 1, item.Best!, "test", work, null, TestContext.Current.CancellationToken));
        Assert.Contains("SHA-256", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyToWork_BiggerFileOnTheStick_IsRefused()
    {
        string folder = Folder();
        string cab = SourceFile("netwtw.cab", "a cab");
        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);
        OfflineDrivers.WriteManifest(folder, List(), [package]);
        File.WriteAllText(Path.Combine(folder, "packages", "1-Network-Intel-Wi-Fi-6-AX200-160MHz", "netwtw.cab"), "a cab and much more");
        var check = OfflineDrivers.Check(folder, [Wifi()], _win11);
        var item = check.Run.Results.Single().Check!;
        string work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;

        await Assert.ThrowsAsync<PackageVerificationException>(
            () => OfflineDrivers.CopyToWorkAsync(check, item, 0, 1, item.Best!, "test", work, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Updater_OfflineRun_RefusesAPlanFromAnotherCheck()
    {
        string folder = Folder();
        string cab = SourceFile("netwtw.cab", "a cab");
        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);
        OfflineDrivers.WriteManifest(folder, List(), [package]);
        var check = OfflineDrivers.Check(folder, [Wifi()], _win11);

        // The same package described again is not the check's candidate object, so it can't be traced to a file.
        var foreign = PlanItem(Wifi(), WifiCandidate());

        await Assert.ThrowsAsync<ArgumentException>(
            () => Updater.RunAsync([foreign], check, _win11, null!, new UpdateOptions(), null, null, TestContext.Current.CancellationToken));
    }
}
