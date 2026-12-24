using System.Security.Cryptography;
using System.Text;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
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
        var check = OfflineDrivers.Check(folder, [Wifi(), Audio()], _win11, history: null);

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

        var check = OfflineDrivers.Check(folder, [Wifi("23.5.0.3")], _win11, history: null);

        Assert.Equal(UpdateStatus.UpToDate, Assert.Single(check.Run.Results).Check!.Status);
    }

    [Fact]
    public void Check_EmptyFolder_SaysNothingWasDownloaded()
    {
        var ex = Assert.Throws<InvalidDataException>(() => OfflineDrivers.Check(Folder(), [Wifi()], _win11, history: null));
        Assert.Contains("no downloaded drivers", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CopyToWork_CopiesAndChecksTheHash()
    {
        string folder = Folder();
        string cab = SourceFile("netwtw.cab", "a cab");
        var package = OfflineDrivers.WritePackage(folder, [], OfflinePackageKind.Cab, [(cab, "netwtw.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken);
        OfflineDrivers.WriteManifest(folder, List(), [package]);
        var check = OfflineDrivers.Check(folder, [Wifi()], _win11, history: null);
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
        var check = OfflineDrivers.Check(folder, [Wifi()], _win11, history: null);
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
        var check = OfflineDrivers.Check(folder, [Wifi()], _win11, history: null);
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
        var check = OfflineDrivers.Check(folder, [Wifi()], _win11, history: null);

        // The same package described again is not the check's candidate object, so it can't be traced to a file.
        var foreign = PlanItem(Wifi(), WifiCandidate());

        await Assert.ThrowsAsync<ArgumentException>(
            () => Updater.RunAsync([foreign], [], check, _win11, null!, new UpdateOptions(), null, null, TestContext.Current.CancellationToken));
    }

    private static readonly GpuDriverOffer _release = new()
    {
        Vendor = GpuVendor.Nvidia,
        Channel = GpuChannel.GameReady,
        Title = "GeForce Game Ready Driver",
        Version = "621.47",
        Date = new DateOnly(2026, 12, 1),
        DownloadUrl = new Uri("https://us.download.nvidia.com/Windows/621.47/621.47-desktop.exe"),
    };

    private static GpuDevice Nvidia(string subsystem = "16F110DE", string driver = "32.0.15.6636") => GpuDevices.From(new Device
    {
        InstanceId = $@"PCI\VEN_10DE&DEV_2684&SUBSYS_{subsystem}&REV_A1\4&1",
        FriendlyName = "NVIDIA GeForce RTX 4090",
        ClassName = "Display",
        HardwareIds = [$@"PCI\VEN_10DE&DEV_2684&SUBSYS_{subsystem}&REV_A1"],
        Driver = new InstalledDriver { Provider = "NVIDIA", Version = driver, Date = new DateOnly(2024, 12, 5) },
    })!;

    /// <summary>A folder with one installer for <paramref name="card"/>, as a download leaves it.</summary>
    private string FolderWithCard(GpuDevice card, GpuDriverOffer? offer = null)
    {
        string folder = Folder();
        string installer = SourceFile("621.47-desktop.exe", "an installer");
        const string Relative = "packages/1-Graphics-NVIDIA-GeForce-RTX-4090";
        var files = PackageFolder.Write(folder, Relative, [(installer, "621.47-desktop.exe")], TestContext.Current.CancellationToken);
        OfflineDrivers.WriteManifest(folder, List(), [], [OfflineCard.From(offer ?? _release, card, Relative, files)]);
        return folder;
    }

    [Fact]
    public void Check_OffersTheFoldersInstallerForItsCardOnly()
    {
        var other = Nvidia("00001043");
        string folder = FolderWithCard(Nvidia());

        var check = OfflineDrivers.Check(folder, [Wifi(), Nvidia().Device, other.Device], _win11, history: null);

        Assert.True(check.Cards[0].HasUpdate);
        Assert.Equal("621.47", check.Cards[0].Offer!.Version);
        Assert.True(check.Has(check.Cards[0].Offer!));
        Assert.True(check.Cards[1].NotChecked);
        Assert.Null(check.Cards[1].Offer);

        // NVIDIA's setup updates every NVIDIA card, also one the folder says nothing about.
        Assert.Equal([other.Device.InstanceId], check.Cards[0].PackageAlsoFor);
        Assert.True(OfflineDrivers.HasCard(check.Manifest, check.Cards[0]));
        Assert.False(OfflineDrivers.HasCard(check.Manifest, check.Cards[0] with { Gpu = other }));
    }

    [Fact]
    public void Check_NeverOffersACardAnOlderDriver()
    {
        var newer = Nvidia(driver: "32.0.16.2150");

        var check = OfflineDrivers.Check(FolderWithCard(newer), [newer.Device], _win11, history: null);

        Assert.Equal(GpuUpdateState.UpToDate, Assert.Single(check.Cards).State);
    }

    [Fact]
    public void Check_RefusesAnInstallerFromAnAddressItsMakerDoesNotHave()
    {
        string folder = FolderWithCard(Nvidia(), _release with { DownloadUrl = new Uri("https://nvidia.example.com/621.47-desktop.exe") });

        Assert.Throws<InvalidDataException>(() => OfflineDrivers.Check(folder, [Nvidia().Device], _win11, history: null));
    }

    [Fact]
    public void AnInstaller_IsCopiedAsItWasDownloaded_AndRefusedWhenItChanged()
    {
        string folder = FolderWithCard(Nvidia());
        var card = Assert.Single(OfflineDrivers.ReadManifest(folder)!.Cards);
        string work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;

        string copy = OfflineCards.CopyToWork(folder, card, work, TestContext.Current.CancellationToken);

        Assert.Equal("an installer", File.ReadAllText(copy));
        Assert.StartsWith(work, copy, StringComparison.OrdinalIgnoreCase);
        Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(copy)!));

        File.WriteAllText(PackageFolder.PathIn(folder, card.Folder + "/" + card.Files[0].Path), "another one!");
        string again = Directory.CreateDirectory(Path.Combine(_root, "work2")).FullName;
        Assert.Throws<PackageVerificationException>(() => OfflineCards.CopyToWork(folder, card, again, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Updater_OfflineRun_RefusesACardFromAnotherCheck()
    {
        string folder = FolderWithCard(Nvidia());
        var check = OfflineDrivers.Check(folder, [Nvidia().Device], _win11, history: null);
        var foreign = OfflineDrivers.Check(folder, [Nvidia().Device], _win11, history: null).Cards[0];

        await Assert.ThrowsAsync<ArgumentException>(
            () => Updater.RunAsync([], [new CardPlan(foreign, [])], check, _win11, null!, new UpdateOptions(), null, null, TestContext.Current.CancellationToken));
    }

    /// <summary>A stick takes minutes for 1 GB: the row has to move all the time, first while writing, then while reading back.</summary>
    [Fact]
    public void WritingAndCopying_TellHowFarTheyAre()
    {
        string folder = Folder();
        byte[] content = new byte[5 * 1024 * 1024 / 2];
        string first = SourceFile("a.cab", "");
        string second = SourceFile("b.cab", "");
        File.WriteAllBytes(first, content);
        File.WriteAllBytes(second, content);
        var steps = new List<(int Percent, bool ReadingBack)>();

        var package = OfflineDrivers.WritePackage(
            folder, [], OfflinePackageKind.Folder, [(first, "a.cab"), (second, "b.cab")], PlanItem(Wifi(), WifiCandidate()), TestContext.Current.CancellationToken, progress: (percent, back) => steps.Add((percent, back)));

        Assert.Equal([20, 40, 50, 70, 90, 100], steps.Where(s => !s.ReadingBack).Select(s => s.Percent));
        Assert.Equal([20, 40, 50, 70, 90, 100], steps.Where(s => s.ReadingBack).Select(s => s.Percent));
        Assert.Equal(steps.OrderBy(s => s.ReadingBack).ThenBy(s => s.Percent), steps);

        var copied = new List<long>();
        PackageFolder.Read(folder, package.Folder, package.Files, Path.Combine(_root, "work"), "differs", TestContext.Current.CancellationToken, PackageFolder.ByPercent((done, all) => copied.Add(done * 100 / all)));
        Assert.Equal([20, 40, 50, 70, 90, 100], copied);
    }

    /// <summary>NVIDIA took 622.10 back: the row must not say "already in the folder" while the other PC would get 622.10.</summary>
    [Fact]
    public void HasCard_LooksAtTheOneThatWouldBeInstalled()
    {
        var card = Nvidia();
        var files = new[] { new OfflineFile("a.exe", new string('a', 64), 1) };
        var old = OfflineCard.From(_release, card, "packages/1", files);
        var withdrawn = OfflineCard.From(_release with { Version = "622.10", DownloadUrl = new Uri("https://us.download.nvidia.com/Windows/622.10/a.exe") }, card, "packages/2", files);
        var offered = new GpuCheck(card, GpuChannel.GameReady, _release, GpuUpdateState.UpdateAvailable, null, null);
        OfflineManifest Manifest(params OfflineCard[] cards) => new() { SchemaVersion = 2, CreatedUtc = _listCreated, ToolVersion = "0.9.2", ListCreatedUtc = _listCreated, Packages = [], Cards = cards };

        Assert.False(OfflineDrivers.HasCard(Manifest(old, withdrawn), offered));
        Assert.True(OfflineDrivers.HasCard(Manifest(withdrawn, old), offered));
    }

    [Fact]
    public async Task Download_OfAReleaseThatIsThereAlready_MakesItTheOneToInstall()
    {
        var card = Nvidia();
        string folder = FolderWithCard(card);
        var list = List();
        var there = OfflineDrivers.ReadManifest(folder)!.Cards[0];
        var withdrawn = there with { Folder = "packages/2", Version = "622.10", DownloadUrl = "https://us.download.nvidia.com/Windows/622.10/a.exe" };
        OfflineDrivers.WriteManifest(folder, list, [], [there, withdrawn]);
        File.WriteAllText(Path.Combine(folder, OfflineFolder.ListFile), DumpSerializer.Serialize(list));
        var second = Nvidia("00001043");
        GpuCheck Offered(GpuDevice gpu) => new(gpu, GpuChannel.GameReady, _release, GpuUpdateState.UpdateAvailable, null, null);

        var outcome = await OfflineDrivers.DownloadAsync(folder, list, [], [Offered(card), Offered(second)], _win11, 1, null, null, TestContext.Current.CancellationToken);

        Assert.All(outcome.Entries, e => Assert.Equal((OfflineSaveResult.AlreadyInFolder, there.Folder), (e.Result, e.Folder)));
        var cards = OfflineDrivers.ReadManifest(folder)!.Cards;
        Assert.Equal(["622.10", "621.47"], cards.Select(c => c.Version));
        Assert.True(cards[1].IsFor(card) && cards[1].IsFor(second));
    }
}
