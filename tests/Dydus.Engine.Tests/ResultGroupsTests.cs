using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Engine.Tests;

public class ResultGroupsTests
{
    private static readonly Device _device = new() { InstanceId = "PCI\\X\\1", FriendlyName = "X", HardwareIds = ["PCI\\X"] };

    private static DeviceResult Result(UpdateStatus status, uint? problem = null, bool manualOnly = false)
    {
        var device = _device with { ProblemCode = problem };
        var candidate = new DriverCandidate { Source = "Test", Id = "1", Title = "X", Version = new DriverVersion(2, 0, 0, 0), Date = new DateOnly(2026, 1, 1) };
        var offer = status == UpdateStatus.UpdateAvailable ? new DriverOffer(candidate, "PCI\\X", 0) : null;
        return new DeviceResult(device, new DeviceUpdateCheck(device, status, offer, manualOnly, []), null, false);
    }

    private static ResultGroup? Of(DeviceResult result, params Device[] others) =>
        ResultGroups.Of(result, ResultGroups.Blocked([result], [result.Device, .. others], AppSettings.Default), AppSettings.Default);

    [Fact]
    public void Of_EveryGroup()
    {
        Assert.Equal(ResultGroup.MissingDriver, Of(Result(UpdateStatus.UpdateAvailable, problem: 28)));
        Assert.Equal(ResultGroup.Updates, Of(Result(UpdateStatus.UpdateAvailable)));
        Assert.Equal(ResultGroup.Updates, Of(Result(UpdateStatus.UpdateAvailable, manualOnly: true)));
        Assert.Equal(ResultGroup.NoDriverFound, Of(Result(UpdateStatus.NotFound, problem: 28)));
        Assert.Equal(ResultGroup.UpToDate, Of(Result(UpdateStatus.UpToDate)));
        Assert.Null(Of(Result(UpdateStatus.NotFound)));
    }

    [Fact]
    public void Of_TheNewestDriverThatDoesNotWork_IsNotAMissingOne()
    {
        var broken = Result(UpdateStatus.UpToDate, problem: 31);
        Assert.Equal(ResultGroup.NotWorking, Of(broken with { Device = broken.Device with { Driver = new InstalledDriver { Version = "2.0.0.0" } } }));
        Assert.Equal(ResultGroup.NoDriverFound, Of(broken));
    }

    [Fact]
    public void Of_ASharedId_CantBeInstalled()
    {
        var other = new Device { InstanceId = "PCI\\X\\2", HardwareIds = ["PCI\\X&REV_01", "PCI\\X"] };
        var update = Result(UpdateStatus.UpdateAvailable);

        Assert.Equal(ResultGroup.NotInstallable, Of(update, other));
        Assert.Equal(1, Assert.Single(ResultGroups.Blocked([update], [update.Device, other], AppSettings.Default)).Value);

        // Nothing offered, nothing to block; and add-ons may go onto several devices.
        Assert.Equal(ResultGroup.UpToDate, Of(Result(UpdateStatus.UpToDate), other));
        Assert.Equal(ResultGroup.MissingAddon, Of(update with { Check = update.Check! with { MissingAddons = [update.Check!.Best!] } }, other));
    }

    [Fact]
    public void Of_AnIgnoredUpdate_IsIgnored_AlsoWithASharedId()
    {
        var other = new Device { InstanceId = "PCI\\X\\2", HardwareIds = ["PCI\\X"] };
        var settings = AppSettings.Default.Ignore(new IgnoredUpdate(_device.InstanceId, "X", null));
        var update = Result(UpdateStatus.UpdateAvailable);
        Assert.Equal(ResultGroup.Ignored, ResultGroups.Of(update, ResultGroups.Blocked([update], [update.Device, other], settings), settings));
    }
}
