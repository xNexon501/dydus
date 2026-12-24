using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Engine.Tests;

public class UpdatePlannerTests
{
    private static Device Dev(string id, string className, params string[] hardwareIds) =>
        new() { InstanceId = id, FriendlyName = id, ClassName = className, HardwareIds = hardwareIds.Length > 0 ? hardwareIds : [id] };

    private static DeviceResult Result(Device device, UpdateStatus status = UpdateStatus.UpdateAvailable, bool manualOnly = false, string? error = null, bool notChecked = false)
    {
        if (error is not null)
        {
            return new DeviceResult(device, null, error, notChecked);
        }

        var candidate = new DriverCandidate { Source = "Test", Id = device.InstanceId, Title = device.InstanceId, Version = new DriverVersion(2, 0, 0, 0), Date = new DateOnly(2026, 1, 1) };
        var offer = status == UpdateStatus.UpdateAvailable ? new DriverOffer(candidate, device.HardwareIds[0], 0) : null;
        return new DeviceResult(device, new DeviceUpdateCheck(device, status, offer, manualOnly, []), null, notChecked);
    }

    private static CheckRun Run(params DeviceResult[] results) => new(results, [], false, [], []);

    [Fact]
    public void Plan_All_LeavesOutManualOnlyAndCountsThem()
    {
        var net = Dev("NET-1", "Net");
        var chipset = Dev("CHIPSET-1", "System");
        var sata = Dev("SATA-1", "HDC");
        var check = Run(Result(net), Result(chipset), Result(sata, manualOnly: true), Result(Dev("OK-1", "System"), UpdateStatus.UpToDate));

        var plan = UpdatePlanner.Plan(check, [net, chipset, sata], null);

        Assert.Equal(["CHIPSET-1", "NET-1"], plan.Items.Select(c => c.Device.InstanceId));
        Assert.Empty(plan.Skipped);
        Assert.Empty(plan.UnknownIds);
        Assert.Equal(1, plan.ManualOnlyAvailable);
    }

    [Fact]
    public void Plan_OnlyMissing_LeavesWorkingDevicesAlone()
    {
        var none = Dev("NONE", "Net");
        var broken = Dev("BROKEN", "System") with { Driver = new InstalledDriver { Version = "1.0.0.0" }, ProblemCode = 39 };
        var works = Dev("WORKS", "Net") with { Driver = new InstalledDriver { Version = "1.0.0.0" } };
        var unread = Dev("UNREAD", "Net") with { DriverUnread = true };
        var sata = Dev("SATA", "HDC");
        var check = Run(Result(none), Result(broken), Result(works), Result(unread), Result(sata, manualOnly: true));

        var plan = UpdatePlanner.Plan(check, [none, broken, works, unread, sata], null, onlyMissing: true);

        // A storage controller stays the user's own choice, also without a driver.
        Assert.Equal(["BROKEN", "NONE"], plan.Items.Select(c => c.Device.InstanceId).Order(StringComparer.Ordinal));
        Assert.Equal(1, plan.ManualOnlyAvailable);
    }

    /// <summary>Windows installs a package on every device it fits, so a missing driver can't go in without the twin's update.</summary>
    [Fact]
    public void Plan_OnlyMissing_TakesTheWorkingTwinAlong()
    {
        var none = Dev("A", "Net", "USB\\VID_1&PID_1");
        var works = Dev("B", "Net", "USB\\VID_1&PID_1") with { Driver = new InstalledDriver { Version = "1.0.0.0" } };
        var other = Dev("C", "Net", "USB\\VID_2&PID_2") with { Driver = new InstalledDriver { Version = "1.0.0.0" } };

        // The same package for both: one ID in the source.
        var (forA, forB) = (Result(none), Result(works));
        forB = forB with { Check = forB.Check! with { Best = forA.Check!.Best } };
        var plan = UpdatePlanner.Plan(Run(forA, forB, Result(other)), [none, works, other], null, onlyMissing: true);

        Assert.Equal(["A", "B"], plan.Items.Select(c => c.Device.InstanceId).Order(StringComparer.Ordinal));
        Assert.Empty(plan.Skipped);
    }

    [Fact]
    public void Plan_All_StorageSetting_IncludesManualOnly()
    {
        var chipset = Dev("CHIPSET-1", "System");
        var sata = Dev("SATA-1", "HDC");
        var check = Run(Result(chipset), Result(sata, manualOnly: true));

        var plan = UpdatePlanner.Plan(check, [chipset, sata], null, AppSettings.Default with { SelectStorageDrivers = true });

        Assert.Equal(["CHIPSET-1", "SATA-1"], plan.Items.Select(c => c.Device.InstanceId));
        Assert.Equal(0, plan.ManualOnlyAvailable);
    }

    [Fact]
    public void Plan_All_LeavesOutIgnoredAndCountsThem_NamedDevicesStillInstall()
    {
        var net = Dev("NET-1", "Net");
        var chipset = Dev("CHIPSET-1", "System");
        var sata = Dev("SATA-1", "HDC");
        var check = Run(Result(net), Result(chipset), Result(sata, manualOnly: true));
        var settings = AppSettings.Default
            .Ignore(new IgnoredUpdate("NET-1", "Net", "2.0.0.0"))
            .Ignore(new IgnoredUpdate("SATA-1", "Sata", null));

        var all = UpdatePlanner.Plan(check, [net, chipset, sata], null, settings);
        var named = UpdatePlanner.Plan(check, [net, chipset, sata], ["NET-1"], settings);

        Assert.Equal(["CHIPSET-1"], all.Items.Select(c => c.Device.InstanceId));
        Assert.Equal(2, all.Ignored);
        Assert.Equal(0, all.ManualOnlyAvailable);
        Assert.Equal(["NET-1"], named.Items.Select(c => c.Device.InstanceId));
        Assert.Equal(0, named.Ignored);
    }

    [Fact]
    public void Plan_NamedDevices_IncludesManualOnlyAndReportsUnknownIds()
    {
        var sata = Dev("SATA-1", "HDC");
        var check = Run(Result(sata, manualOnly: true));

        var plan = UpdatePlanner.Plan(check, [sata], ["sata-1", "MISSING-1"]);

        Assert.Equal(["SATA-1"], plan.Items.Select(c => c.Device.InstanceId));
        Assert.Equal(["MISSING-1"], plan.UnknownIds);
    }

    [Fact]
    public void Plan_SharedMatchedId_IsSkippedWithTheCount()
    {
        var first = Dev("USB\\A\\1", "USB", "USB\\VID_1234&PID_5678");
        var twin = Dev("USB\\A\\2", "USB", "USB\\VID_1234&PID_5678");
        var check = Run(Result(first));

        var plan = UpdatePlanner.Plan(check, [first, twin], null);

        Assert.Empty(plan.Items);
        var skipped = Assert.Single(plan.Skipped);
        Assert.Equal("USB\\A\\1", skipped.Check.Device.InstanceId);
        Assert.StartsWith("1 other device(s) share the ID USB\\VID_1234&PID_5678", skipped.Reason, StringComparison.Ordinal);
    }

    private static DeviceResult Twin(int n, string? running = null, params string[] ids)
    {
        var device = Dev($"USB\\A\\{n}", "USB", ids.Length > 0 ? ids : ["USB\\VID_1234&PID_5678"]) with { Driver = running is null ? null : new InstalledDriver { Version = running } };
        var candidate = new DriverCandidate { Source = "Test", Id = "same", Title = "Driver", Version = new DriverVersion(2, 0, 0, 0), Date = new DateOnly(2026, 1, 1) };
        return new DeviceResult(device, new DeviceUpdateCheck(device, UpdateStatus.UpdateAvailable, new DriverOffer(candidate, device.HardwareIds[0], 0), false, []), null, false);
    }

    /// <summary>The laptop's sensor and audio pairs: each blocked the other for good, although both had the same update.</summary>
    [Fact]
    public void Plan_TwinsWithTheSamePackage_BothGoIn()
    {
        var (first, second) = (Twin(1), Twin(2));

        var plan = UpdatePlanner.Plan(Run(first, second), [first.Device, second.Device], null);

        Assert.Equal(2, plan.Items.Count);
        Assert.Empty(plan.Skipped);
        Assert.Same(second.Check, Assert.Single(SharedIds.Together(first.Check!, first.Check!.Best!.MatchedId, plan.Items)));
    }

    /// <summary>Whoever leaves one of them out (not ticked, ignored) must not get its driver changed through the other.</summary>
    [Fact]
    public void Plan_OnlyOneOfTheTwins_IsSkipped()
    {
        var (first, second) = (Twin(1), Twin(2));
        var check = Run(first, second);
        Device[] present = [first.Device, second.Device];

        Assert.Empty(UpdatePlanner.Plan(check, present, [first.Device.InstanceId]).Items);
        var ignored = UpdatePlanner.Plan(check, present, null, AppSettings.Default.Ignore(new IgnoredUpdate(second.Device.InstanceId, "x", null)));
        Assert.Empty(ignored.Items);
        Assert.Single(ignored.Skipped);
    }

    [Fact]
    public void Plan_ATwinThatRunsThisVersionAlready_IsNotInTheWay()
    {
        var first = Twin(1);
        var device = Twin(2).Device;
        var current = device with { Driver = new InstalledDriver { Version = "2.0.0.0", Date = new DateOnly(2026, 1, 1) } };

        Assert.Single(UpdatePlanner.Plan(Run(first), [first.Device, current], null).Items);
        Assert.Empty(UpdatePlanner.Plan(Run(first), [first.Device, device with { Driver = new InstalledDriver { Version = "1.0.0.0", Date = new DateOnly(2026, 1, 1) } }], null).Items);
        Assert.Empty(UpdatePlanner.Plan(Run(first), [first.Device, device with { Driver = new InstalledDriver { Version = "2.0.0.0", Date = new DateOnly(2025, 1, 1) } }], null).Items);
    }

    /// <summary>The second is out because of a third device, so the first one's twin is not in the run either.</summary>
    [Fact]
    public void Plan_ATwinThatIsBlockedItself_BlocksTheOther()
    {
        var first = Twin(1);
        var second = Twin(2, null, "USB\\OTHER", "USB\\VID_1234&PID_5678");
        var third = Dev("USB\\B\\1", "USB", "USB\\OTHER");

        var plan = UpdatePlanner.Plan(Run(first, second), [first.Device, second.Device, third], null);

        Assert.Empty(plan.Items);
        Assert.Equal(2, plan.Skipped.Count);
    }

    [Fact]
    public void Plan_TwinsWithDifferentPackages_AreSkipped()
    {
        var first = Twin(1);
        var second = Twin(2);
        second = second with { Check = second.Check! with { Best = second.Check.Best! with { Candidate = second.Check.Best.Candidate with { Id = "other" } } } };

        Assert.Empty(UpdatePlanner.Plan(Run(first, second), [first.Device, second.Device], null).Items);
    }

    [Fact]
    public void DeviceResult_Status_ErrorAndNotCheckedTakePrecedenceAsInTheCheck()
    {
        Assert.Equal(DeviceStatus.Error, Result(Dev("A", "System"), error: "boom").Status);
        Assert.Equal(DeviceStatus.UpdateAvailable, Result(Dev("B", "System"), notChecked: true).Status);
        Assert.Equal(DeviceStatus.NotChecked, Result(Dev("C", "System"), UpdateStatus.NotFound, notChecked: true).Status);
        Assert.Equal(DeviceStatus.UpToDate, Result(Dev("D", "System"), UpdateStatus.UpToDate).Status);
        Assert.Equal(DeviceStatus.NotFound, Result(Dev("E", "System"), UpdateStatus.NotFound).Status);
    }
}
