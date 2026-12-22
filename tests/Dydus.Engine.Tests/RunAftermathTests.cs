using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;

namespace Dydus.Engine.Tests;

public class RunAftermathTests
{
    /// <summary>Found and installed at the end of the run, made anew by Windows, or only looked up: the list shows the PC as it is now.</summary>
    [Fact]
    public void Apply_WhatTheRunLookedUpAtItsEnd()
    {
        static Device Dev(string id, string hardwareId) => new() { InstanceId = id, HardwareIds = [hardwareId], Driver = new InstalledDriver { Version = "1.0" } };
        static DeviceResult Of(Device device, UpdateStatus status, bool notChecked = false) => new(device, new DeviceUpdateCheck(device, status, null, false, []), null, notChecked);
        var (kept, pending, old, again, added) = (Dev("KEPT", "K"), Dev("PENDING", "P"), Dev("OLD", "O"), Dev("AGAIN", "O"), Dev("ADDED", "A"));
        var run = new CheckRun([Of(kept, UpdateStatus.UpToDate), Of(pending, UpdateStatus.NotFound, notChecked: true), Of(old, UpdateStatus.UpdateAvailable)], [], false, [], []);
        var outcome = new UpdateOutcome([], UpdateStop.Completed)
        {
            LookedUp = [Of(pending, UpdateStatus.UpToDate), Of(again, UpdateStatus.UpToDate), Of(added, UpdateStatus.NotFound)],
        };

        var after = RunAftermath.Apply(run, outcome, [kept, pending, again, added]);

        Assert.Equal(["KEPT", "PENDING", "AGAIN", "ADDED"], after.Results.Select(r => r.Device.InstanceId));
        Assert.DoesNotContain(after.Results, r => r.CatalogPending);
    }

    /// <summary>Stopped after the bus driver: the devices behind it are new ones for Windows, but what waits for them stays on the list.</summary>
    [Fact]
    public void Apply_ADeviceMadeAnewThatTheRunDidNotGetTo_KeepsItsOffer()
    {
        var before = new Device { InstanceId = "OLD", HardwareIds = ["O"] };
        var offer = new DriverOffer(new DriverCandidate { Source = "Test", Id = "1", Title = "X", Version = new DriverVersion(2, 0, 0, 0), Date = new DateOnly(2026, 1, 1) }, "O", 0);
        var run = new CheckRun([new DeviceResult(before, new DeviceUpdateCheck(before, UpdateStatus.UpdateAvailable, offer, false, []), null, false)], [], false, [], []);

        var after = Assert.Single(RunAftermath.Apply(run, new UpdateOutcome([], UpdateStop.Cancelled), [before with { InstanceId = "NEW" }]).Results);

        Assert.Equal(DeviceStatus.UpdateAvailable, after.Status);
        Assert.Equal("NEW", after.Check!.Device.InstanceId);
    }

    private static Device Dev(string id, string? version, uint? problem = null) => new()
    {
        InstanceId = id,
        FriendlyName = id,
        HardwareIds = [id],
        ProblemCode = problem,
        Driver = version is null ? null : new InstalledDriver { Version = version },
    };

    private static DeviceResult Offered(Device device) => new(
        device,
        new DeviceUpdateCheck(
            device,
            UpdateStatus.UpdateAvailable,
            new DriverOffer(new DriverCandidate { Source = "Test", Id = "1", Title = "X", Version = new DriverVersion(2, 0, 0, 0), Date = new DateOnly(2026, 1, 1) }, device.InstanceId, 0),
            false,
            []),
        null,
        NotChecked: true);

    private static HistoryEntry Entry(Device device, InstallResult result, string? message = null) => new(
        "1", DateTimeOffset.UnixEpoch, device.InstanceId, device.DisplayName, device.InstanceId,
        new HistoryDriver(device.Driver?.Version, null, null, null), new HistoryDriver("2.0.0.0", null, "Maker", null), null, "Test 1", result, message, null);

    private static CheckRun Run(params DeviceResult[] results) => new(results, [], false, [], []);

    [Theory]
    [InlineData(InstallResult.Installed)]
    [InlineData(InstallResult.KeptCurrent)]
    public void Apply_InstalledOrKept_IsNoLongerOffered(InstallResult result)
    {
        var device = Dev("A", "1.0.0.0", problem: 28);
        var now = Dev("A", "2.0.0.0");

        var after = Assert.Single(RunAftermath.Apply(Run(Offered(device)), [Entry(device, result)], [now]).Results);

        Assert.Equal(DeviceStatus.UpToDate, after.Status);
        Assert.Same(now, after.Device);
        Assert.False(after.CatalogPending);
    }

    [Fact]
    public void Apply_ARestartIsNeeded_ShowsTheNewDriver()
    {
        var device = Dev("A", null, problem: 28);

        var after = Assert.Single(RunAftermath.Apply(Run(Offered(device)), [Entry(device, InstallResult.RebootRequired)], [device]).Results);

        Assert.Equal(DeviceStatus.UpToDate, after.Status);
        Assert.Equal("2.0.0.0", after.Device.Driver?.Version);
        Assert.Null(after.Device.ProblemCode);
    }

    [Fact]
    public void Apply_InstalledButStillBroken_IsListedAsAProblem()
    {
        var device = Dev("A", "1.0.0.0");
        var after = Assert.Single(RunAftermath.Apply(Run(Offered(device)), [Entry(device, InstallResult.Installed)], [Dev("A", "2.0.0.0", problem: 31)]).Results);
        Assert.Equal(ResultSection.NoDriverFound, ResultSections.Classify(after));
    }

    [Fact]
    public void Apply_CancelledFailedAndUntouched_AreStillOffered()
    {
        var cancelled = Dev("A", "1.0.0.0");
        var failed = Dev("B", "1.0.0.0");
        var untouched = Offered(Dev("C", "1.0.0.0"));

        var after = RunAftermath.Apply(
            Run(Offered(cancelled), Offered(failed), untouched),
            [Entry(cancelled, InstallResult.Failed, Updater.CancelledReason), Entry(failed, InstallResult.Failed, "the download timed out")],
            [cancelled]).Results;

        Assert.All(after, r => Assert.Equal(DeviceStatus.UpdateAvailable, r.Status));
        Assert.Equal(["A", "B", "C"], after.Select(r => r.Device.InstanceId));
        Assert.Same(untouched, after[2]);
    }

    [Fact]
    public void NewDevices_OnlyOnesThatNeedADriver()
    {
        Device[] before = [Dev("A", "1.0.0.0")];
        Device[] now = [Dev("a", "1.0.0.0"), Dev("B", null, problem: 28), Dev("C", "1.0.0.0")];
        Assert.Equal(1, RunAftermath.NewDevices(before, now));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Apply_InstalledButNotSeenAfterwards_HasTheNewDriver(bool othersRead)
    {
        var device = Dev("A", null, problem: 28);

        var after = Assert.Single(RunAftermath.Apply(Run(Offered(device)), [Entry(device, InstallResult.Installed)], othersRead ? [Dev("B", "1.0.0.0")] : null).Results);

        Assert.Equal("2.0.0.0", after.Device.Driver?.Version);
        Assert.Equal(ResultSection.UpToDate, ResultSections.Classify(after));
    }

    [Fact]
    public void Apply_ARollback_ShowsTheDeviceAsItIsNow()
    {
        var installed = Dev("A", "3.0.0.0", problem: 10);
        var back = Dev("A", "2.0.0.0");

        var after = Assert.Single(RunAftermath.Apply(Run(Offered(installed)), [Entry(installed, InstallResult.RolledBack)], [back]).Results);

        Assert.Same(back, after.Device);
        Assert.Equal(ResultSection.UpToDate, ResultSections.Classify(after));
    }

    [Fact]
    public void DeviceAfter_AnAddonOrAFailure_LeavesTheDriver()
    {
        var device = Dev("A", "1.0.0.0");
        Assert.Same(device, RunAftermath.DeviceAfter(Entry(device, InstallResult.Installed) with { Addon = "ext 1.0" }, device, null));
        Assert.Same(device, RunAftermath.DeviceAfter(Entry(device, InstallResult.Failed), device, null));
    }
}
