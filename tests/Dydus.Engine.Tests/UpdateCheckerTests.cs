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

        var merged = UpdateChecker.Merge(
            previous, UpdateChecker.Results([pending, stillPending], _win11, candidates, Catalog((stillPending, new SourceBusyException("busy"))), notCheckedWhenUnreachable: false));

        Assert.Same(doneResult, merged.Results[0]);
        Assert.Equal(DeviceStatus.UpdateAvailable, merged.Results[1].Status);
        Assert.Same(catalog, merged.Results[1].Check!.Best!.Candidate);
        Assert.False(merged.Results[1].NotChecked);
        Assert.Equal(DeviceStatus.NotChecked, merged.Results[2].Status);
        Assert.Equal(["a note"], merged.Notes);
    }

    [Theory]
    [InlineData(@"UEFI\RES_{F5536E63-E4C0-4E0D-84D4-E8E152B1BA65}\0", "f2e7dd72-6468-4e36-b6f1-6488f42c1b52", false)]
    [InlineData(@"UEFI\RES_{F5536E63-E4C0-4E0D-84D4-E8E152B1BA65}\0", null, false)]
    [InlineData(@"SWD\FW\0", "f2e7dd72-6468-4e36-b6f1-6488f42c1b52", false)]
    [InlineData(@"PCI\VEN_8086&DEV_43EF\0", "4d36e97d-e325-11ce-bfc1-08002be10318", true)]
    public void Checkable_LeavesOutFirmware(string instanceId, string? setupClass, bool looked)
    {
        var device = new Device { InstanceId = instanceId, HardwareIds = [instanceId[..^2]], ClassGuid = setupClass is null ? null : new Guid(setupClass) };

        Assert.Equal(looked, UpdateChecker.Checkable([device]).Devices.Count == 1);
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

        // The rest keeps its order: devices without a driver before the others.
        Assert.Equal([wifi, audio, chipset], UpdateChecker.CatalogQueue([audio, chipset, wifi], networkFirst: true));
        Assert.Equal([audio, wifi, chipset], UpdateChecker.CatalogQueue([chipset, audio, wifi], networkFirst: false));
    }

    private static UpdateChecker.CatalogFindings Catalog(params (Device Device, SourceException Error)[] errors) =>
        new(new UpdateChecker.Findings(), errors.ToDictionary(e => e.Device, e => e.Error), UpdateChecker.CatalogReach.Asked);

    private static DeviceResult ResultOf(Device device, List<DriverCandidate> candidates, UpdateChecker.CatalogFindings catalog, bool offline = false) =>
        Assert.Single(UpdateChecker.Results([device], _win11, new Dictionary<Device, List<DriverCandidate>> { [device] = candidates }, catalog, offline));

    [Fact]
    public void Results_BusyCatalog_LeavesTheDeviceForLaterAndKeepsItsOffer()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        var busy = Catalog((device, new SourceBusyException("busy")));

        Assert.Equal(DeviceStatus.NotChecked, ResultOf(device, [], busy).Status);

        var offered = ResultOf(device, [Candidate(device.InstanceId, "Dell", new DriverVersion(2, 0, 0, 0))], busy);
        Assert.Equal(DeviceStatus.UpdateAvailable, offered.Status);
        Assert.True(offered.CatalogPending);
    }

    [Fact]
    public void Results_FailedLookup_IsAnErrorUnlessThereIsAnOffer()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        var failed = Catalog((device, new SourceException("boom")));

        Assert.Equal("boom", ResultOf(device, [], failed).Error);

        var offered = ResultOf(device, [Candidate(device.InstanceId, "Dell", new DriverVersion(2, 0, 0, 0))], failed);
        Assert.Equal(DeviceStatus.UpdateAvailable, offered.Status);
        Assert.False(offered.CatalogPending);
    }

    [Fact]
    public void Results_UnreachableCatalog_IsNotCheckedOnlyWhenWindowsUpdateFailedToo()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        var unreachable = Catalog((device, new SourceException("no network", new HttpRequestException(HttpRequestError.NameResolutionError))));

        Assert.Equal(DeviceStatus.NotChecked, ResultOf(device, [], unreachable, offline: true).Status);
        Assert.Equal(DeviceStatus.Error, ResultOf(device, [], unreachable).Status);
    }

    private UpdateChecker.CatalogFindings? _resolved;

    /// <summary>Runs the replacement of one Windows Update offer (2.0) for a device that has 1.0.</summary>
    private async Task<UpdateChecker.Findings> ResolveAsync(
        Device device, Func<string, DriverVersion, Task<DriverCandidate?>> findExact, UpdateChecker.Findings? catalog = null, InstallHistory? history = null, DriverCandidate? other = null)
    {
        var windowsUpdate = new UpdateChecker.Findings();
        windowsUpdate.Of(device).Add(Candidate(device.InstanceId, DriverCandidate.WindowsUpdateSourceName, new DriverVersion(2, 0, 0, 0)));
        var found = new UpdateChecker.CatalogFindings(catalog ?? new UpdateChecker.Findings(), new Dictionary<Device, SourceException>(), UpdateChecker.CatalogReach.Asked);
        _resolved = await UpdateChecker.ResolveWindowsUpdateAsync(windowsUpdate, found, findExact, _ => other is null ? [] : [other], _win11, history, log: null);
        return windowsUpdate;
    }

    /// <summary>What a PC maker's or Intel's list has, with one package that Windows already refused on the device as it is.</summary>
    [Fact]
    public void AddMakers_APackageThatKeptTheDriver_IsNotOfferedAgain()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        var refused = Candidate(device.InstanceId, "Intel", new DriverVersion(3, 0, 0, 0)) with { Id = "932829" };
        var other = refused with { Id = "874350", Version = new DriverVersion(2, 0, 0, 0) };
        var kept = new HistoryEntry(
            "1", DateTimeOffset.Now, device.InstanceId, "Device", device.InstanceId, new("1.0.0.0", null, null, "oem1.inf"), new("3.0.0.0", null, null, null), null,
            "Intel 932829", InstallResult.KeptCurrent, "not better", null);
        var history = InstallHistory.Empty with { Entries = [kept] };

        var found = new UpdateChecker.Findings();
        UpdateChecker.AddMakers(found, device, [refused, refused, other], history);

        Assert.Equal([other], found.Of(device));
        Assert.Contains("Intel 932829", Assert.Single(found.Notes), StringComparison.Ordinal);

        // With another driver on the device it is a new question.
        var changed = Dev("TEST_DEV_1", "1.5.0.0");
        UpdateChecker.AddMakers(found, changed, [refused], history);
        Assert.Equal([refused], found.Of(changed));
    }

    private static Task<DriverCandidate?> NotThere(string id, DriverVersion version) => Task.FromResult<DriverCandidate?>(null);

    [Fact]
    public async Task ResolveWindowsUpdate_OfferTheCatalogHas_BecomesTheCatalogsPackage()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        var exact = Candidate(device.InstanceId, "Microsoft Update Catalog", new DriverVersion(2, 0, 0, 0));

        var resolved = await ResolveAsync(device, (id, version) =>
        {
            Assert.Equal(device.InstanceId, id);
            Assert.Equal(new DriverVersion(2, 0, 0, 0), version);
            return Task.FromResult<DriverCandidate?>(exact);
        });

        Assert.Equal([exact], resolved.Of(device));
        Assert.Empty(resolved.Notes);
    }

    [Fact]
    public async Task ResolveWindowsUpdate_OfferTheDevicesOwnLookupFound_IsNotAskedAbout()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        var catalog = new UpdateChecker.Findings();
        catalog.Of(device).Add(Candidate(device.InstanceId, "Microsoft Update Catalog", new DriverVersion(2, 0, 0, 0)));

        var resolved = await ResolveAsync(device, (_, _) => throw new InvalidOperationException("asked"), catalog);

        Assert.Empty(resolved.Of(device));
        Assert.Empty(resolved.Notes);
    }

    [Fact]
    public async Task ResolveWindowsUpdate_OfferNobodyCanDownload_IsTakenOutWithANote()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");

        var resolved = await ResolveAsync(device, NotThere);

        Assert.Empty(resolved.Of(device));
        Assert.Contains("only Windows Update itself can install it", Assert.Single(resolved.Notes), StringComparison.Ordinal);

        // Without a working driver it stays: its row says that Windows Update has one.
        var broken = device with { ProblemCode = 28 };
        Assert.Single((await ResolveAsync(broken, NotThere)).Of(broken));
    }

    /// <summary>
    /// A device without a working driver keeps an offer that nobody can download, so that its failed install says who has one. But not when
    /// another source has a driver that goes in: seen with Intel's Bluetooth driver, the same version in Windows Update and not in the catalog.
    /// </summary>
    [Fact]
    public async Task ResolveWindowsUpdate_OfferNobodyCanDownload_NeverHidesOneThatGoesIn()
    {
        var broken = Dev("TEST_DEV_1", "1.0.0.0") with { ProblemCode = 10 };
        var fromIntel = Candidate(broken.InstanceId, "Intel", new DriverVersion(2, 0, 0, 0)) with { DateIsRelease = true };
        var catalog = new UpdateChecker.Findings();
        catalog.Of(broken).Add(Candidate(broken.InstanceId, "Microsoft Update Catalog", new DriverVersion(1, 5, 0, 0)));

        Assert.Single((await ResolveAsync(broken, NotThere)).Of(broken));
        Assert.Single((await ResolveAsync(broken, NotThere, other: fromIntel with { Version = new DriverVersion(1, 0, 0, 0) })).Of(broken));

        var resolved = await ResolveAsync(broken, NotThere, other: fromIntel);
        Assert.Empty(resolved.Of(broken));
        Assert.Contains("only Windows Update itself can install it", Assert.Single(resolved.Notes), StringComparison.Ordinal);
        Assert.Empty((await ResolveAsync(broken, NotThere, catalog)).Of(broken));
    }

    [Fact]
    public async Task ResolveWindowsUpdate_CatalogBusy_KeepsTheOffer()
    {
        var device = Dev("TEST_DEV_1", "1.0.0.0");

        var resolved = await ResolveAsync(device, (_, _) => throw new SourceBusyException("busy"));

        Assert.Equal(DriverCandidate.WindowsUpdateSourceName, Assert.Single(resolved.Of(device)).Source);

        // Asked about again later; the offer is not settled yet.
        Assert.IsType<SourceBusyException>(_resolved!.Errors[device]);
        Assert.True(ResultOf(device, resolved.Of(device), _resolved).CatalogPending);
    }

    [Fact]
    public void KnownCandidates_OfADeviceNotDone_AreAllOfThem()
    {
        // The maker's offer lost to Windows Update's, which may turn out not to be available.
        var device = Dev("TEST_DEV_1", "1.0.0.0");
        List<DriverCandidate> all =
        [
            Candidate(device.InstanceId, DriverCandidate.WindowsUpdateSourceName, new DriverVersion(5, 0, 0, 0)),
            Candidate(device.InstanceId, "Dell", new DriverVersion(4, 0, 0, 0)),
        ];

        Assert.Equal(all, UpdateChecker.KnownCandidates(ResultOf(device, all, Catalog((device, new SourceBusyException("busy"))))));
        Assert.Null(ResultOf(device, all, Catalog()).Found);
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

    [Fact]
    public void Fail_KeepsWhoAndWhy_AndOnlyAnUnexpectedErrorGoesToTheLogWhole()
    {
        var log = new List<string>();
        var found = new UpdateChecker.Findings();

        Assert.Equal(SourceProblem.ServerError, found.Fail("Dell", new SourceException("Dell answered 503") { Status = System.Net.HttpStatusCode.ServiceUnavailable }, log.Add));
        Assert.Equal(new SourceFailure("Dell", SourceProblem.ServerError) { Technical = "SourceException: Dell answered 503" }, found.Failure);
        Assert.Equal(["Dell failed: Dell answered 503"], found.Notes);
        Assert.Empty(log);

        Assert.Equal(SourceProblem.Own, found.Fail("Intel", new InvalidOperationException("surprise"), log.Add));
        Assert.Contains("InvalidOperationException", Assert.Single(log), StringComparison.Ordinal);
        Assert.Equal(SourceProblem.Unreadable, found.Fail("HP", new SourceException("list.cab", new Dydus.Windows.Trust.PackageVerificationException("not signed")), log.Add));
    }

    [Fact]
    public void IsFailure_EverythingButTheUsersCancel()
    {
        using var cancel = new CancellationTokenSource();

        Assert.True(UpdateChecker.IsFailure(new InvalidOperationException(), cancel.Token));
        Assert.True(UpdateChecker.IsFailure(new TaskCanceledException("a timeout"), cancel.Token));
        cancel.Cancel();
        Assert.False(UpdateChecker.IsFailure(new OperationCanceledException(), cancel.Token));
    }

    [Fact]
    public void WithoutPending_DevicesTheNextRoundAsksAbout_AreNoFailureYet()
    {
        var (a, b) = (Dev(@"PCI\A", "1.0"), Dev(@"PCI\B", "1.0"));
        var errors = new Dictionary<Device, SourceException> { [a] = new("no answer"), [b] = new("no answer") };
        var check = DriverRanker.Check(a, _win11, []);
        var failure = new SourceFailure("Microsoft Update Catalog", SourceProblem.NoAnswer, 2);
        DeviceResult pending = new(a, check, null, NotChecked: true), failed = new(b, null, "no answer", NotChecked: false);

        Assert.Equal(1, UpdateChecker.WithoutPending(failure, [pending, failed], errors)?.Devices);
        Assert.Null(UpdateChecker.WithoutPending(failure, [pending, pending with { Device = b }], errors));
        Assert.Equal("Dell", UpdateChecker.WithoutPending(new SourceFailure("Dell", SourceProblem.NoAnswer), [pending], errors)?.Source);
    }

    [Fact]
    public void MergeFailures_ALaterRoundAddsItsDevices()
    {
        SourceFailure[] earlier = [new("Dell", SourceProblem.NoAnswer), new("Microsoft Update Catalog", SourceProblem.ServerError, 2)];

        Assert.Same(earlier, UpdateChecker.Merge(earlier, later: null));
        Assert.Equal(
            [earlier[0], new SourceFailure("Microsoft Update Catalog", SourceProblem.NoAnswer, 5)],
            UpdateChecker.Merge(earlier, new SourceFailure("Microsoft Update Catalog", SourceProblem.NoAnswer, 3)));
    }

    [Fact]
    public async Task ResolveWindowsUpdate_UnexpectedErrorInTheCatalog_KeepsTheOffer()
    {
        var device = Dev(@"PCI\A", "1.0");
        var windowsUpdate = new UpdateChecker.Findings();
        windowsUpdate.Of(device).Add(Candidate(@"PCI\A", DriverCandidate.WindowsUpdateSourceName, new DriverVersion(2, 0, 0, 0)));
        var catalog = new UpdateChecker.CatalogFindings(new UpdateChecker.Findings(), new Dictionary<Device, SourceException>(), UpdateChecker.CatalogReach.Asked);

        await UpdateChecker.ResolveWindowsUpdateAsync(windowsUpdate, catalog, (_, _) => throw new InvalidOperationException("surprise"), _ => [], _win11, history: null, log: null);

        Assert.Single(windowsUpdate.Of(device));
    }
}
