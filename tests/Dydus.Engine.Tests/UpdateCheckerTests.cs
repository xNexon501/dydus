using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Sources;

namespace Dydus.Engine.Tests;

public class UpdateCheckerTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26100);

    private static Device Dev(string id, string version) => new()
    {
        InstanceId = id,
        FriendlyName = id,
        ClassName = "System",
        HardwareIds = [id],
        Driver = new InstalledDriver { Version = version, Date = new DateOnly(2025, 1, 1), InfPath = "oem1.inf" },
    };

    private static DriverCandidate Candidate(string id, string source, DriverVersion version) => new()
    {
        Source = source,
        Id = source + "-" + version,
        Title = id,
        Version = version,
        Date = new DateOnly(2026, 1, 1),
        Architectures = ["amd64"],
        MinOsBuild = 26100,
        HardwareIds = [id],
    };

    [Fact]
    public void KnownCandidates_BestAndRejected()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        var older = Candidate(device.InstanceId, "WU", new DriverVersion(0, 9, 0, 0));
        var newer = Candidate(device.InstanceId, "WU", new DriverVersion(2, 0, 0, 0));
        var check = DriverRanker.Check(device, _win11, [older, newer]);

        var known = UpdateChecker.KnownCandidates(new DeviceResult(device, check, null, NotChecked: true));

        Assert.Equal(2, known.Count);
        Assert.Contains(older, known);
        Assert.Contains(newer, known);
    }

    [Fact]
    public void CatalogPending_IncludesADeviceWithAMakerOffer()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        var makerOffer = DriverRanker.Check(device, _win11, [Candidate(device.InstanceId, "Maker", new DriverVersion(2, 0, 0, 0))]);

        var pending = new DeviceResult(device, makerOffer, null, NotChecked: true);
        var failed = new DeviceResult(device, null, "failed", NotChecked: true);
        var checkedOne = new DeviceResult(device, makerOffer, null, NotChecked: false);

        Assert.Equal(DeviceStatus.UpdateAvailable, pending.Status);
        Assert.True(pending.CatalogPending);
        Assert.False(failed.CatalogPending);
        Assert.False(checkedOne.CatalogPending);
    }

    [Fact]
    public void Merge_RanksOnlyTheLookedUpDevicesAgain()
    {
        var done = Dev("TEST_DEV_1", "1.0.0.0");
        var pending = Dev("TEST_DEV_2", "1.0.0.0");
        var stillPending = Dev("TEST_DEV_3", "1.0.0.0");
        var doneResult = new DeviceResult(done, DriverRanker.Check(done, _win11, []), null, NotChecked: false);
        var previous = new CheckRun(
            [
                doneResult,
                new DeviceResult(pending, DriverRanker.Check(pending, _win11, []), null, NotChecked: true),
                new DeviceResult(stillPending, DriverRanker.Check(stillPending, _win11, []), null, NotChecked: true),
            ],
            ["a note"],
            false,
            [],
            []);
        var catalog = Candidate(pending.InstanceId, "Microsoft Update Catalog", new DriverVersion(1, 5, 0, 0));
        var candidates = new Dictionary<Device, List<DriverCandidate>> { [pending] = [catalog], [stillPending] = [] };

        var merged = UpdateChecker.Merge(previous, _win11, candidates, new Dictionary<Device, string>(), new HashSet<Device> { stillPending });

        Assert.Same(doneResult, merged.Results[0]);
        Assert.Equal(DeviceStatus.UpdateAvailable, merged.Results[1].Status);
        Assert.Same(catalog, merged.Results[1].Check!.Best!.Candidate);
        Assert.False(merged.Results[1].NotChecked);
        Assert.Equal(DeviceStatus.NotChecked, merged.Results[2].Status);
        Assert.Equal(["a note"], merged.Notes);
    }

    [Fact]
    public void Merge_ErrorReplacesTheCheck()
    {
        var device = Dev("TEST_DEV_2", "1.0.0.0");
        var previous = new CheckRun([new DeviceResult(device, DriverRanker.Check(device, _win11, []), null, NotChecked: true)], [], false, [], []);

        var merged = UpdateChecker.Merge(
            previous, _win11, new Dictionary<Device, List<DriverCandidate>> { [device] = [] }, new Dictionary<Device, string> { [device] = "boom" }, new HashSet<Device>());

        Assert.Equal(DeviceStatus.Error, Assert.Single(merged.Results).Status);
    }

    [Fact]
    public void Checkable_LeavesOutGpusTheirPackageComponentsAndDevicesWithoutIds()
    {
        var gpu = new Device
        {
            InstanceId = @"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C1\6&42AAD26&0&00000008",
            Enumerator = "PCI",
            ClassName = "Display",
            HardwareIds = [@"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C1"],
        };
        var component = new Device
        {
            InstanceId = @"SWD\DRIVERENUM\AMDOCL&7&7CA0005&0",
            Enumerator = "SWD",
            ParentInstanceId = gpu.InstanceId,
            ClassName = "SoftwareComponent",
            HardwareIds = [@"SWC\AMDOCL-25.10"],
        };
        var chipset = Dev("TEST_CHIPSET_1", "1.0.0.0");
        var noIds = new Device { InstanceId = @"ROOT\LEGACY\0000", ClassName = "System" };

        var (devices, gpus, components) = UpdateChecker.Checkable([gpu, component, chipset, noIds]);

        Assert.Equal([chipset], devices);
        Assert.Equal([gpu], gpus.Select(g => g.Device));
        Assert.Equal([component], components);
    }

    private static Device NoDriver(string id, params string[] compatibleIds) => new()
    {
        InstanceId = id,
        FriendlyName = id,
        HardwareIds = [id],
        CompatibleIds = compatibleIds,
        ProblemCode = 28,
    };

    [Fact]
    public void CatalogQueue_SavedList_NetworkAdaptersFirst()
    {
        var audio = NoDriver("AUDIO_1", @"PCI\CC_0403");
        var chipset = Dev("CHIPSET_1", "1.0.0.0");
        var wifi = NoDriver("WIFI_1", @"PCI\CC_0280");
        var devices = new List<Device> { audio, chipset, wifi };
        var candidates = devices.ToDictionary(d => d, _ => new List<DriverCandidate>());

        var queue = UpdateChecker.CatalogQueue(devices, candidates, _win11, networkFirst: true);

        // The rest keeps the budget order: devices without a driver before third-party drivers.
        Assert.Equal([wifi, audio, chipset], queue);
    }

    [Fact]
    public void CatalogQueue_ThisPc_KeepsTheBudgetOrder()
    {
        var audio = NoDriver("AUDIO_1", @"PCI\CC_0403");
        var chipset = Dev("CHIPSET_1", "1.0.0.0");
        var wifi = NoDriver("WIFI_1", @"PCI\CC_0280");
        var devices = new List<Device> { chipset, audio, wifi };
        var candidates = devices.ToDictionary(d => d, _ => new List<DriverCandidate>());

        var queue = UpdateChecker.CatalogQueue(devices, candidates, _win11, networkFirst: false);

        Assert.Equal([audio, wifi, chipset], queue);
    }

    [Fact]
    public void CatalogQueue_SavedList_NetworkAdapterWithAMakerOfferStillBeforeOthers()
    {
        var audio = NoDriver("AUDIO_1", @"PCI\CC_0403");
        var wifi = NoDriver("WIFI_1", @"PCI\CC_0280");
        var devices = new List<Device> { audio, wifi };
        var candidates = devices.ToDictionary(d => d, _ => new List<DriverCandidate>());
        var download = new PackageDownload(new Uri("https://downloads.dell.com/a.exe"), "a.exe", new byte[32], null);
        candidates[wifi].Add(Candidate("WIFI_1", "Dell", new DriverVersion(2, 0, 0, 0)) with { Download = download });

        var queue = UpdateChecker.CatalogQueue(devices, candidates, _win11, networkFirst: true);

        Assert.Equal([wifi, audio], queue);
    }

    [Fact]
    public void WithoutRefused_LeavesOutADriverWindowsKeptTheOldOneOver_WithOneNote()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        var refused = Candidate(device.InstanceId, "Microsoft Update Catalog", new DriverVersion(2, 0, 0, 0));
        var newer = Candidate(device.InstanceId, "Microsoft Update Catalog", new DriverVersion(3, 0, 0, 0));
        var entry = new HistoryEntry(
            "1", DateTimeOffset.UnixEpoch, device.InstanceId, "X", device.InstanceId, new HistoryDriver("1.0.0.0", null, null, null),
            new HistoryDriver("2.0.0.0", null, null, null), null, "Microsoft Update Catalog abc", InstallResult.KeptCurrent, "kept", null);
        var history = InstallHistory.Empty.Add(entry);
        var notes = new List<string>();

        Assert.Equal([newer], UpdateChecker.WithoutRefused(device, [refused, refused with { Id = "other" }, newer], history, notes));
        Assert.Equal([refused], UpdateChecker.WithoutRefused(device, [refused], history: null, notes));

        Assert.Contains("2.0.0.0 not offered again", Assert.Single(notes), StringComparison.Ordinal);
    }

    [Fact]
    public void IsUnreachable_OnlyWhenNothingAnswered()
    {
        static SourceException Failed(Exception? inner) => new("failed", inner!);

        Assert.True(UpdateChecker.IsUnreachable(Failed(new HttpRequestException(HttpRequestError.NameResolutionError))));
        Assert.True(UpdateChecker.IsUnreachable(Failed(new HttpRequestException(HttpRequestError.ConnectionError))));
        Assert.False(UpdateChecker.IsUnreachable(Failed(new HttpRequestException(HttpRequestError.SecureConnectionError))));
        Assert.False(UpdateChecker.IsUnreachable(Failed(new OperationCanceledException())));
        Assert.False(UpdateChecker.IsUnreachable(Failed(null)));
    }

    [Fact]
    public void IsOffline_OnlyWhenNoSourceAnswered()
    {
        static bool Offline(bool wuaFailed, bool makerAnswered, UpdateChecker.CatalogReach reach, bool internet) =>
            UpdateChecker.IsOffline(wuaFailed, makerAnswered, reach, () => internet);

        Assert.True(Offline(true, false, UpdateChecker.CatalogReach.Unreachable, internet: true));
        Assert.True(Offline(true, false, UpdateChecker.CatalogReach.NotAsked, internet: false));

        // Windows says there is no internet, but a source answered.
        Assert.False(Offline(true, false, UpdateChecker.CatalogReach.Asked, internet: false));
        Assert.False(Offline(true, true, UpdateChecker.CatalogReach.NotAsked, internet: false));
        Assert.False(Offline(true, false, UpdateChecker.CatalogReach.NotAsked, internet: true));
        Assert.False(Offline(false, false, UpdateChecker.CatalogReach.Unreachable, internet: false));
    }
}
