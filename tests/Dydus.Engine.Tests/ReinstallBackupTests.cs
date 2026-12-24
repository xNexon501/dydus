using Dydus.Core.Backup;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Offline;
using Dydus.Windows.Trust;

namespace Dydus.Engine.Tests;

public sealed class ReinstallBackupTests : IDisposable
{
    private const string NetClass = "{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const string MediaClass = "{4d36e96c-e325-11ce-bfc1-08002be10318}";
    private const string ExtensionClass = "{e2f84ce7-8efa-411c-aa69-97454ca4cb57}";
    private const string LanId = @"PCI\VEN_10EC&DEV_8125";
    private const string CodecId = @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26100);
    private static readonly DateOnly _today = new(2026, 12, 11);

    private readonly string _root;

    /// <summary>WHY Windows only: see <see cref="OfflineDriversTests"/>; the backup is written the same way.</summary>
    public ReinstallBackupTests()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The backup folder is written through the Windows user token.");
        _root = Directory.CreateTempSubdirectory("dydus-backup-test-").FullName;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Picked => Directory.CreateDirectory(Path.Combine(_root, "stick")).FullName;

    private static Device Lan(string version = "1168.10.0.0") => new()
    {
        InstanceId = LanId + @"\1",
        FriendlyName = "Realtek 2.5GbE",
        ClassGuid = new Guid(NetClass),
        ClassName = "Net",
        HardwareIds = [LanId],
        Driver = new InstalledDriver { Version = version, Date = new DateOnly(2024, 1, 1), Provider = "Realtek", InfPath = "oem1.inf", MatchingDeviceId = LanId },
    };

    /// <summary>A codec on Windows' own generic HD Audio driver, as right after a reinstall.</summary>
    private static Device Codec() => new()
    {
        InstanceId = CodecId + @"\1",
        FriendlyName = "High Definition Audio Device",
        ClassGuid = new Guid(MediaClass),
        ClassName = "MEDIA",
        HardwareIds = [CodecId],
        CompatibleIds = [@"HDAUDIO\FUNC_01&VEN_10EC", @"HDAUDIO\FUNC_01"],
        Driver = new InstalledDriver { Version = "10.0.26100.1", Date = new DateOnly(2024, 4, 1), Provider = "Microsoft", InfPath = "hdaudio.inf", MatchingDeviceId = @"HDAUDIO\FUNC_01" },
    };

    private static string Inf(string name, string classGuid, string id, string version) => $$"""
        [Version]
        Signature = "$WINDOWS NT$"
        Class = Net
        ClassGuid = {{classGuid}}
        Provider = "Realtek"
        CatalogFile = {{name}}.cat
        {{(classGuid == ExtensionClass ? "ExtensionId = {c3a63edd-2d27-4b66-b155-5e94b43d926a}" : "")}}
        DriverVer = 12/24/2025,{{version}}

        [Manufacturer]
        "Realtek" = Models, NTamd64

        [Models.NTamd64]
        "Device" = Install, {{id}}

        [SourceDisksNames]
        1 = "Disk"

        [SourceDisksFiles]
        {{name}}.sys = 1
        """;

    /// <summary>A package in a fake driver store folder, with the .pnf file Windows adds.</summary>
    private StorePackage Store(string published, string name, string classGuid, string id, string version)
    {
        string dir = Directory.CreateDirectory(Path.Combine(_root, "store", published)).FullName;
        File.WriteAllText(Path.Combine(dir, name + ".inf"), Inf(name, classGuid, id, version));
        File.WriteAllText(Path.Combine(dir, name + ".cat"), "not a signature");
        File.WriteAllText(Path.Combine(dir, name + ".sys"), "sys of " + name);
        File.WriteAllText(Path.Combine(dir, name + ".PNF"), "Windows' own");
        return new StorePackage { PublishedName = published, OriginalName = name + ".inf", Inf = DriverInf.Load(Path.Combine(dir, name + ".inf")) };
    }

    private BackupItem LanItem(params StorePackage[] addons) =>
        new(Store("oem1.inf", "rtlan", NetClass, LanId, "1168.28.1224.2025"), [Lan()], true, addons);

    private BackupItem CodecItem() => new(Store("oem2.inf", "rtaudio", MediaClass, CodecId, "6.0.9700.1"), [Codec()], true, []);

    private StorePackage Extension() => Store("oem3.inf", "ext", ExtensionClass, LanId, "1.0.0.1");

    /// <summary>What <see cref="ReinstallBackup.ReadStored"/> gives, without the signature check (test files are not signed).</summary>
    private ReinstallBackup.StoredPackage ReadUnsigned(StorePackage package) => new(
        PackageInf.Read(package.OriginalName, package.Inf, _win11),
        PackageFolder.ListFiles(Path.Combine(_root, "store", package.PublishedName), n => n.EndsWith(".pnf", StringComparison.OrdinalIgnoreCase)));

    private BackupSaveOutcome Save(IReadOnlyList<BackupItem> items, Func<StorePackage, ReinstallBackup.StoredPackage>? read = null, CancellationToken? ct = null) =>
        ReinstallBackup.Save(Picked, items, "line 1\nline 2", "Gigabyte Z590 D", _win11, _today, read ?? ReadUnsigned, null, ct ?? TestContext.Current.CancellationToken);

    private async Task<(BackupCheck Check, Updater.Fetched Fetched)> Copied(string folder, Device device)
    {
        var check = ReinstallBackup.Check(folder, [device], _win11, () => []);
        var item = Assert.Single(check.Run.Results).Check!;
        string work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        var fetched = await ReinstallBackup.CopyToWorkAsync(check, new Updater.FolderItem(item, 0, 1, item.Best!, "test", work, null), TestContext.Current.CancellationToken);
        return (check, fetched);
    }

    [Fact]
    public void Save_WritesDriversAddonsManifestAndReadme()
    {
        var outcome = Save([LanItem(Extension()), CodecItem()]);

        Assert.Equal(Path.Combine(Picked, "DYDUS-backup-2026-12-11"), outcome.Folder);
        Assert.All(outcome.Entries, e => Assert.NotNull(e.Saved));
        var manifest = BackupManifestSerializer.ReadFile(Path.Combine(outcome.Folder!, "manifest.json"));
        Assert.Equal("Gigabyte Z590 D", manifest.PcModel);
        Assert.Equal(["packages/1-Network-Realtek-2.5GbE", "packages/3-High-Definition-Audio-Device"], manifest.Packages.Select(p => p.Folder));
        Assert.Equal(Path.Combine(outcome.Folder!, "packages", "1-Network-Realtek-2.5GbE"), outcome.NetworkFolder);
        var lan = manifest.Packages[0];
        Assert.True(lan.NetworkAdapter);
        Assert.Equal("rtlan.inf", lan.Inf);
        Assert.Equal(["rtlan.cat", "rtlan.inf", "rtlan.sys"], lan.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.Equal("packages/2-Addon-ext", Assert.Single(lan.Addons).Folder);
        Assert.Equal("sys of ext", File.ReadAllText(Path.Combine(outcome.Folder!, "packages", "2-Addon-ext", "ext.sys")));
        Assert.Equal("line 1\r\nline 2", File.ReadAllText(Path.Combine(outcome.Folder!, "README.txt")));
        Assert.False(File.Exists(Path.Combine(outcome.Folder!, "manifest.json.tmp")));
    }

    /// <summary>The user looks for the network driver in Windows' setup; the results stay in the order of the choice.</summary>
    [Fact]
    public void Save_NetworkDriversGetTheFirstNumbers()
    {
        var outcome = Save([CodecItem(), LanItem()]);

        Assert.Equal([2, 1], outcome.Entries.Select(e => PackageFolderName.NumberOf(e.Saved!.Folder)));
    }

    /// <summary>A worn-out or fake stick: found out now, not after the reinstall.</summary>
    [Fact]
    public void Write_AFileThatReadsBackDifferently_IsAnErrorAndLeavesNothing()
    {
        string source = Path.Combine(_root, "a.sys");
        File.WriteAllText(source, "driver");

        var error = Assert.Throws<DriveReadBackException>(() => PackageFolder.Write(
            Picked, "packages/1", [(source, "a.sys")], TestContext.Current.CancellationToken, readBack: _ => (new string('0', 64), 6)));

        Assert.Contains("a.sys", error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(Picked, "packages", "1")));
    }

    /// <summary>A stick with less room than it says: the last driver was written over the first one, which was fine right after it was written.</summary>
    [Fact]
    public void Save_ReadsEverythingBackAfterTheLastDriver()
    {
        int written = 0;
        (string, long) ReadBack(string path)
        {
            written = Math.Max(written, Directory.GetDirectories(Path.Combine(Picked, "DYDUS-backup-2026-12-11", "packages")).Length);
            byte[] bytes = path.Contains("1-Network", StringComparison.Ordinal) ? [1] : File.ReadAllBytes(path);
            return (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), bytes.Length);
        }

        Assert.Throws<DriveReadBackException>(() => ReinstallBackup.Save(Picked, [LanItem(), CodecItem()], "", null, _win11, _today, ReadUnsigned, null, TestContext.Current.CancellationToken, ReadBack));

        Assert.Equal(2, written);
        Assert.False(Directory.Exists(Path.Combine(Picked, "DYDUS-backup-2026-12-11")));
    }

    [Fact]
    public void NetworkFolder_NamesEveryNetworkDriver_TheConnectedOnesFirst()
    {
        var usb = new BackupItem(Store("oem4.inf", "rtusb", NetClass, LanId, "10.50.0.1"), [Lan() with { FriendlyName = "A USB adapter" }], false, []);
        var wifi = new BackupItem(Store("oem5.inf", "wifi", NetClass, LanId, "23.0.0.1"), [Lan() with { FriendlyName = "Wi-Fi" }], true, []);

        var outcome = Save([usb, CodecItem(), LanItem(), wifi]);

        Assert.Equal(Path.Combine(outcome.Folder!, "packages", "1-Network-Realtek-2.5GbE") + ", 2-Network-Wi-Fi, 3-Network-A-USB-adapter", outcome.NetworkFolder);
        Assert.Null(Save([CodecItem()]).NetworkFolder);
    }

    [Fact]
    public void Save_Again_MakesANewFolderNextToTheEarlierOne()
    {
        var item = LanItem();
        string first = Save([item]).Folder!;

        var second = ReinstallBackup.Save(first, [item], "", null, _win11, _today, ReadUnsigned, null, TestContext.Current.CancellationToken);

        Assert.Equal(first + "-2", second.Folder);
        Assert.Equal([second.Folder!, first], ReinstallBackup.FindFolders(Picked));
    }

    [Fact]
    public void Save_PackageWithAnotherSignature_IsReportedAndTheOthersAreSaved()
    {
        var outcome = Save([LanItem(), CodecItem()], p => p.PublishedName == "oem1.inf" ? throw new PackageVerificationException("signed by someone else") : ReadUnsigned(p));

        Assert.Null(outcome.Entries[0].Saved);
        Assert.Equal("signed by someone else", outcome.Entries[0].Message);
        Assert.NotNull(outcome.Entries[1].Saved);
        Assert.Single(ReinstallBackup.Check(outcome.Folder!, [Lan(), Codec()], _win11).Manifest.Packages);
    }

    [Fact]
    public void Save_AddonTheRestoreWouldRefuse_IsLeftOutAndReported()
    {
        // The driver of real hardware, not an extension INF or a component.
        var outcome = Save([LanItem(Store("oem4.inf", "other", NetClass, @"PCI\VEN_1234&DEV_0001", "1.0.0.0"))]);

        var entry = Assert.Single(outcome.Entries);
        Assert.Empty(entry.Saved!.Addons);
        Assert.Equal("other.inf", Assert.Single(entry.AddonProblems).Package.OriginalName);
    }

    [Fact]
    public void Save_NothingUsable_LeavesNoFolder()
    {
        var outcome = Save([LanItem()], _ => throw new PackageVerificationException("no"));

        Assert.Null(outcome.Folder);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Picked));
    }

    [Fact]
    public void Save_CancelledWhileCopying_LeavesNoHalfBackup()
    {
        using var stop = new CancellationTokenSource();
        var progress = new StopAfterFirstSaved(stop);

        var outcome = ReinstallBackup.Save(Picked, [LanItem(), CodecItem()], "", null, _win11, _today, ReadUnsigned, progress, stop.Token);

        Assert.True(outcome.Cancelled);
        Assert.Null(outcome.Folder);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Picked));
    }

    private sealed class StopAfterFirstSaved(CancellationTokenSource stop) : IProgress<UpdateEvent>
    {
        public void Report(UpdateEvent value)
        {
            if (value is BackupEntryDone)
            {
                stop.Cancel();
            }
        }
    }

    [Fact]
    public void FindFolders_NewestFirst_AndARenamedBackupItself()
    {
        foreach (string name in (string[])["DYDUS-backup-2026-12-11-10", "DYDUS-backup-2026-12-11-2", "DYDUS-backup-2026-12-12", "DYDUS-backup-2026-12-11", "my drivers"])
        {
            string dir = Directory.CreateDirectory(Path.Combine(Picked, name)).FullName;
            File.WriteAllText(Path.Combine(dir, "manifest.json"), "{}");
        }

        // Never finished: no manifest.
        Directory.CreateDirectory(Path.Combine(Picked, "DYDUS-backup-2026-12-13"));

        Assert.Equal(
            ["DYDUS-backup-2026-12-12", "DYDUS-backup-2026-12-11-10", "DYDUS-backup-2026-12-11-2", "DYDUS-backup-2026-12-11"],
            ReinstallBackup.FindFolders(Picked).Select(Path.GetFileName));
        string renamed = Path.Combine(Picked, "my drivers");
        Assert.Equal([renamed], ReinstallBackup.FindFolders(renamed));
        Assert.Empty(ReinstallBackup.FindFolders(_root));
    }

    [Fact]
    public void Check_OffersTheMakersDriverOverTheGenericOne_AndNeverADowngrade()
    {
        string folder = Save([LanItem(), CodecItem()]).Folder!;

        var check = ReinstallBackup.Check(folder, [Lan("1168.30.0.0"), Codec()], _win11);

        Assert.Equal(UpdateStatus.UpToDate, check.Run.Results[0].Check!.Status);
        var audio = check.Run.Results[1].Check!;
        Assert.Equal(new DriverVersion(6, 0, 9700, 1), audio.Best!.Candidate.Version);
        Assert.Equal(ReinstallBackup.SourceName, audio.Best.Candidate.Source);
        Assert.Equal("rtaudio.inf", check.Packages[audio.Best.Candidate].Inf);
        Assert.Empty(check.Unusable);
    }

    [Fact]
    public void Check_DamagedInf_IsReportedAndTheOthersStay()
    {
        string folder = Save([LanItem(), CodecItem()]).Folder!;
        File.Delete(Path.Combine(folder, "packages", "1-Network-Realtek-2.5GbE", "rtlan.inf"));

        var check = ReinstallBackup.Check(folder, [Lan(), Codec()], _win11);

        Assert.Equal("rtlan.inf", Assert.Single(check.Unusable).Package.Inf);
        Assert.Equal(UpdateStatus.NotFound, check.Run.Results[0].Check!.Status);
        Assert.Equal(UpdateStatus.UpdateAvailable, check.Run.Results[1].Check!.Status);
    }

    [Fact]
    public void Check_FolderWithoutAManifest_IsNotABackup() =>
        Assert.Throws<InvalidDataException>(() => ReinstallBackup.Check(Picked, [Lan()], _win11));

    [Fact]
    public async Task CopyToWork_CopiesTheDriverAndItsAddons()
    {
        string folder = Save([LanItem(Extension())]).Folder!;

        var (_, fetched) = await Copied(folder, Lan());

        Assert.Equal(Path.Combine(_root, "work", "1", "copy"), fetched.Cab);
        Assert.True(File.Exists(Path.Combine(fetched.Cab, "rtlan.sys")));
        Assert.True(File.Exists(Path.Combine(_root, "work", "1", "addon1", "ext.inf")));
    }

    [Fact]
    public async Task CopyToWork_ChangedFile_IsRefused()
    {
        string folder = Save([LanItem(Extension())]).Folder!;
        File.WriteAllText(Path.Combine(folder, "packages", "1-Network-Realtek-2.5GbE", "rtlan.sys"), "changed");

        var ex = await Assert.ThrowsAsync<PackageVerificationException>(() => Copied(folder, Lan()));
        Assert.Contains("rtlan.sys", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DamagedAddon_IsNeverUsed_AndTheDriverGoesOn(bool deleted)
    {
        string folder = Save([LanItem(Extension())]).Folder!;
        string file = Path.Combine(folder, "packages", "2-Addon-ext", "ext.sys");
        if (deleted)
        {
            File.Delete(file);
        }
        else
        {
            File.WriteAllText(file, "changed");
        }

        var (check, fetched) = await Copied(folder, Lan());
        var (infs, unusable) = ReinstallBackup.PrepareAddons(check.Manifest.Packages[0].Addons, fetched, _win11, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(Path.Combine(fetched.Cab, "rtlan.sys")));
        Assert.Empty(infs);
        var (inf, reason) = Assert.Single(unusable);
        Assert.Equal("ext.inf", inf);
        Assert.Contains("ext.sys", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddonWithoutMicrosoftsSignature_IsNeverUsed()
    {
        string folder = Save([LanItem(Extension())]).Folder!;
        var (check, fetched) = await Copied(folder, Lan());

        var (infs, unusable) = ReinstallBackup.PrepareAddons(check.Manifest.Packages[0].Addons, fetched, _win11, TestContext.Current.CancellationToken);

        Assert.Empty(fetched.AddonErrors);
        Assert.Empty(infs);
        Assert.Equal("ext.inf", Assert.Single(unusable).Inf);
    }

    [Fact]
    public void Save_PathTooLongForTheBackup_CostsOnlyThatDriver()
    {
        // Short enough on its own, too long with the backup's folder in front.
        string name = new string('a', 98) + "/" + new string('b', 97);
        var outcome = Save([LanItem(), CodecItem()], p =>
        {
            var read = ReadUnsigned(p);
            return p.PublishedName == "oem1.inf" ? read with { Files = [.. read.Files, (read.Files[0].Source, name)] } : read;
        });

        Assert.Null(outcome.Entries[0].Saved);
        Assert.Contains(name, outcome.Entries[0].Message, StringComparison.Ordinal);
        Assert.NotNull(outcome.Entries[1].Saved);
    }

    [Fact]
    public void RenamedBackup_StaysReachable()
    {
        string renamed = Path.Combine(Picked, "my drivers");
        Directory.Move(Save([LanItem()]).Folder!, renamed);

        var next = ReinstallBackup.Save(renamed, [LanItem()], "", null, _win11, _today, ReadUnsigned, null, TestContext.Current.CancellationToken);

        Assert.Equal(Picked, Path.GetDirectoryName(next.Folder));
        Assert.Equal([renamed], ReinstallBackup.FindFolders(renamed));
        Assert.Equal([next.Folder!], ReinstallBackup.FindFolders(Picked));
    }

    [Fact]
    public async Task Prepare_PackageWithoutMicrosoftsSignature_IsRefused()
    {
        string folder = Save([LanItem()]).Folder!;
        var (check, fetched) = await Copied(folder, Lan());

        Assert.Throws<PackageVerificationException>(() => ReinstallBackup.Prepare(check, fetched, Lan(), _win11, TestContext.Current.CancellationToken, out _));
    }

    [Fact]
    public async Task Prepare_DeviceGotANewerDriverMeanwhile_KeepsIt()
    {
        string folder = Save([LanItem()]).Folder!;
        var (check, fetched) = await Copied(folder, Lan());

        var package = ReinstallBackup.Prepare(check, fetched, Lan("1168.30.0.0"), _win11, TestContext.Current.CancellationToken, out string? notAnUpdate);

        Assert.Null(package);
        Assert.Contains("NotNewerVersion", notAnUpdate, StringComparison.Ordinal);
    }

    private StorePackage Component() => Store("oem4.inf", "swc", "{5c4c3332-344d-483c-8739-259e934c9cc8}", @"SWC\VEN_10EC&AID_0001", "1.0.0.5");

    [Fact]
    public void Check_DriverUpToDate_AddonMissing_IsAnUpdateOfTheAddonOnly()
    {
        string folder = Save([LanItem(Extension(), Component())]).Folder!;

        var check = ReinstallBackup.Check(folder, [Lan("1168.30.0.0")], _win11, () => []);

        var lan = Assert.Single(check.Run.Results).Check!;
        Assert.Equal(UpdateStatus.UpdateAvailable, lan.Status);
        Assert.Equal("ext 1.0.0.1", lan.AddonNames);
        var restore = check.AddonRestores[lan.Best!.Candidate];
        Assert.Equal("ext.inf", Assert.Single(restore.Extensions).Addon.Inf);
        Assert.Equal("swc.inf", Assert.Single(restore.Components).Inf);
        Assert.Empty(check.UnusableAddons);
    }

    [Fact]
    public void Check_AddonAlreadyApplied_IsUpToDate()
    {
        var extension = Extension();
        string folder = Save([LanItem(extension)]).Folder!;
        var lan = Lan("1168.30.0.0") with { ExtensionConfigurations = [$"oem3.inf:{LanId},Install,12/24/2025,1.0.0.1"] };

        var check = ReinstallBackup.Check(folder, [lan], _win11, () => [extension]);

        Assert.Equal(UpdateStatus.UpToDate, Assert.Single(check.Run.Results).Check!.Status);
        Assert.Empty(check.AddonRestores);
    }

    /// <summary>The add-ons go along with the driver then, so they are no item of their own.</summary>
    [Fact]
    public void Check_DriverOffered_AddonIsNotListedOnItsOwn()
    {
        string folder = Save([LanItem(Extension())]).Folder!;

        var check = ReinstallBackup.Check(folder, [Lan()], _win11, () => throw new InvalidOperationException("the store is not needed"));

        Assert.Null(Assert.Single(check.Run.Results).Check!.AddonNames);
    }

    [Fact]
    public void Check_TwoDevicesOfOneKind_EachGetsItsOwnItem()
    {
        string folder = Save([LanItem(Extension())]).Folder!;
        var first = Lan("1168.30.0.0");

        var check = ReinstallBackup.Check(folder, [first, first with { InstanceId = LanId + @"\2" }], _win11, () => []);

        Assert.Equal(2, check.AddonRestores.Count);
        Assert.Equal(2, UpdatePlanner.Plan(check.Run, check.Run.Results.Select(r => r.Device), null).Items.Count);
    }

    [Fact]
    public void Check_DamagedAddon_IsNotOfferedAndReported()
    {
        string folder = Save([LanItem(Extension())]).Folder!;
        File.Delete(Path.Combine(folder, "packages", "2-Addon-ext", "ext.inf"));

        var check = ReinstallBackup.Check(folder, [Lan("1168.30.0.0")], _win11, () => []);

        Assert.Equal(UpdateStatus.UpToDate, Assert.Single(check.Run.Results).Check!.Status);
        Assert.Equal("ext.inf", Assert.Single(check.UnusableAddons).Addon.Inf);
    }

    [Fact]
    public async Task AddonOnly_CopiesOnlyTheAddons_AndRefusesThemWithoutMicrosoftsSignature()
    {
        string folder = Save([LanItem(Extension(), Component())]).Folder!;

        var (check, fetched) = await Copied(folder, Lan("1168.30.0.0"));

        Assert.False(Directory.Exists(Path.Combine(_root, "work", "1", "copy")));
        Assert.True(File.Exists(Path.Combine(_root, "work", "1", "addon1", "ext.inf")));
        Assert.True(File.Exists(Path.Combine(_root, "work", "1", "addon2", "swc.inf")));
        var ex = Assert.Throws<PackageVerificationException>(
            () => ReinstallBackup.Prepare(check, fetched, Lan("1168.30.0.0"), _win11, TestContext.Current.CancellationToken, out _));
        Assert.Contains("ext.inf", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Updater_RefusesAPlanFromAnotherCheck()
    {
        string folder = Save([LanItem()]).Folder!;
        var check = ReinstallBackup.Check(folder, [Lan()], _win11);
        var foreign = ReinstallBackup.Check(folder, [Lan()], _win11).Run.Results.Single().Check!;

        await Assert.ThrowsAsync<ArgumentException>(
            () => Updater.RunAsync([foreign], check, _win11, null!, new UpdateOptions(), null, null, TestContext.Current.CancellationToken));
    }
}
