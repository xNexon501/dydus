using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Settings;
using Dydus.Sources;

namespace Dydus.Engine.Tests;

/// <summary>Which devices the end of a run looks up again: a second scan by hand must find nothing the run could have found.</summary>
public class FollowUpTests
{
    private static Device Dev(string id, string? version = "1.0.0.0", uint? problem = null, params string[] ids) => new()
    {
        InstanceId = id,
        HardwareIds = ids.Length > 0 ? ids : [$"PCI\\{id}"],
        ProblemCode = problem,
        Driver = version is null ? null : new InstalledDriver { Version = version },
    };

    private static DeviceResult Result(Device device, UpdateStatus status = UpdateStatus.UpToDate, bool notChecked = false)
    {
        var offer = new DriverOffer(new DriverCandidate { Source = "Test", Id = "1", Title = "X", Version = new DriverVersion(2, 0, 0, 0), Date = new DateOnly(2026, 1, 1) }, device.HardwareIds[0], 0);
        return new DeviceResult(device, new DeviceUpdateCheck(device, status, status == UpdateStatus.UpdateAvailable ? offer : null, false, []), null, notChecked);
    }

    private static HistoryEntry Entry(string device, InstallResult result) => new(
        device, DateTimeOffset.UnixEpoch, device, device, device, new HistoryDriver(null, null, null, null), new HistoryDriver(null, null, null, null), null, "x", result, null, null);

    private static IEnumerable<string> LookedUp(DeviceResult[] results, Device[] now, string[]? planned = null, params HistoryEntry[] entries) =>
        FollowUp.ToLookUp(results, [.. results.Select(r => r.Device)], now, (planned ?? []).ToHashSet(), entries, AppSettings.Default).Select(d => d.InstanceId);

    [Fact]
    public void NothingChanged_NothingToLookUp()
    {
        var device = Dev("A");
        Assert.Empty(LookedUp([Result(device)], [device]));
    }

    [Fact]
    public void NewAndChangedDevices()
    {
        DeviceResult[] before = [Result(Dev("IDS")), Result(Dev("DRIVER")), Result(Dev("BROKEN")), Result(Dev("SAME"))];

        Assert.Equal(
            ["NEW", "IDS", "DRIVER", "BROKEN"],
            LookedUp(before, [Dev("NEW", version: null, problem: 28), Dev("IDS", ids: "PCI\\OTHER"), Dev("DRIVER", "1.5.0.0"), Dev("BROKEN", problem: 31), Dev("SAME")]));
    }

    [Fact]
    public void WhatTheCheckGotNoAnswerFor()
    {
        var (pending, failed) = (Dev("PENDING"), Dev("FAILED"));
        DeviceResult[] before = [Result(pending, UpdateStatus.NotFound, notChecked: true), new DeviceResult(failed, null, "no answer", false)];

        Assert.Equal(["PENDING", "FAILED"], LookedUp(before, [pending, failed]));
    }

    /// <summary>Left unticked by the user: also when Windows makes the device anew under another ID, it is not installed behind their back.</summary>
    [Fact]
    public void WhatTheUserLeftOut_StaysOut()
    {
        var device = Dev("A");
        Assert.Empty(LookedUp([Result(device, UpdateStatus.UpdateAvailable)], [device with { InstanceId = "A&new" }, Dev("A", "1.5.0.0")]));
    }

    /// <summary>The rule names the instance ID the device had before Windows made it anew.</summary>
    [Fact]
    public void AnIgnoredDevice_StaysIgnoredUnderItsNewId()
    {
        var device = Dev("A");
        var settings = AppSettings.Default.Ignore(new IgnoredUpdate("A", "A", null));

        Assert.Empty(FollowUp.ToLookUp([Result(device)], [device], [device with { InstanceId = "A&new" }], new HashSet<string>(), [], settings));
        Assert.Single(FollowUp.ToLookUp([Result(device)], [device], [device with { InstanceId = "A&new" }], new HashSet<string>(), [], AppSettings.Default));
    }

    [Theory]
    [InlineData(InstallResult.Failed, false)]
    [InlineData(InstallResult.KeptCurrent, false)]
    [InlineData(InstallResult.RebootRequired, false)]
    [InlineData(InstallResult.Installed, true)]
    public void AfterItsInstall_OnlyADeviceThatIsAnotherOneNow(InstallResult result, bool lookedUp)
    {
        var before = Result(Dev("A"), UpdateStatus.UpdateAvailable);

        Assert.Empty(LookedUp([before], [Dev("A", "2.0.0.0")], ["A"], Entry("A", result)));
        Assert.Equal(lookedUp, LookedUp([before], [Dev("A", "2.0.0.0", ids: "PCI\\OTHER")], ["A"], Entry("A", result)).Any());
    }

    /// <summary>It was gone when its turn came, and is there again as another device.</summary>
    [Fact]
    public void ADeviceThatCameBackTooLate()
    {
        var before = Result(Dev("A"), UpdateStatus.UpdateAvailable);

        Assert.Equal(["A&new"], LookedUp([before], [Dev("A&new", ids: "PCI\\A")], ["A"], Entry("A", InstallResult.Failed)));
    }

    [Fact]
    public void GraphicsCardsAreNotPartOfIt()
    {
        var card = Dev("CARD", version: null, problem: 28, @"PCI\VEN_10DE&DEV_2684") with { ClassName = "Display" };
        Assert.Empty(LookedUp([], [card]));
    }
}
