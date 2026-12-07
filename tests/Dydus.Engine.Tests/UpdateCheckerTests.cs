using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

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
}
