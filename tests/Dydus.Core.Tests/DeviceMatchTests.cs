using Dydus.Core.DriverPackages;
using Dydus.Core.Hardware;

namespace Dydus.Core.Tests;

public class DeviceMatchTests
{
    private static Device Dev(string id, string? className = "MEDIA", params string[] ids) =>
        new() { InstanceId = id, ClassName = className, HardwareIds = ids.Length > 0 ? ids : ["HDAUDIO\\A"] };

    private static readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase) { "OLD", "TWIN" };

    [Fact]
    public void TheSameInstanceId_WinsOverANewOne() =>
        Assert.Equal("old", DeviceMatch.Find(Dev("OLD"), [Dev("NEW"), Dev("old")], _known)!.InstanceId);

    [Theory]
    [InlineData("MEDIA")]
    [InlineData(null)]
    public void MadeAnew_IsTheOneNewDeviceOfItsKind(string? className) =>
        Assert.Equal("NEW", DeviceMatch.Find(Dev("OLD"), [Dev("NEW", className), Dev("OTHER", "MEDIA", "HDAUDIO\\B")], _known)!.InstanceId);

    [Fact]
    public void NotGuessed()
    {
        // Another one that was there all along, two new ones, another class, another ID.
        Assert.Null(DeviceMatch.Find(Dev("OLD"), [Dev("TWIN")], _known));
        Assert.Null(DeviceMatch.Find(Dev("OLD"), [Dev("NEW1"), Dev("NEW2")], _known));
        Assert.Null(DeviceMatch.Find(Dev("OLD"), [Dev("NEW", "SYSTEM")], _known));
        Assert.Null(DeviceMatch.Find(Dev("OLD"), [Dev("NEW", "MEDIA", "HDAUDIO\\B", "HDAUDIO\\A")], _known));
        Assert.Null(DeviceMatch.Find(Dev("OLD") with { HardwareIds = [] }, [Dev("NEW") with { HardwareIds = [] }], _known));
    }

    [Fact]
    public void IsUnchanged_ComparesWhatDecidesTheDriver()
    {
        var device = Dev("X") with { Driver = new InstalledDriver { Version = "1.0" } };

        Assert.True(DeviceMatch.IsUnchanged(device, device with { FriendlyName = "Other name", HardwareIds = ["hdaudio\\a"] }));
        Assert.False(DeviceMatch.IsUnchanged(device, device with { Driver = new InstalledDriver { Version = "2.0" } }));
        Assert.False(DeviceMatch.IsUnchanged(device, device with { HardwareIds = ["HDAUDIO\\A", "HDAUDIO\\B"] }));
        Assert.False(DeviceMatch.IsUnchanged(device, device with { ProblemCode = 43 }));
    }
}
