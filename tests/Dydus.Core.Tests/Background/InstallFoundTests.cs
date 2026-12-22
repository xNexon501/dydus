using Dydus.Core.Background;

namespace Dydus.Core.Tests.Background;

public class InstallFoundTests
{
    [Theory]
    [InlineData("--install-found drivers", StartRequest.Drivers)]
    [InlineData("--install-found graphics-card", StartRequest.GraphicsCard)]
    [InlineData("--update-app", StartRequest.AppUpdate)]
    public void ParseAppArguments_Accepted(string arguments, StartRequest expected) =>
        Assert.Equal(expected, BackgroundCommands.ParseAppArguments(Split(arguments)));

    [Theory]
    [InlineData("")]
    [InlineData("--install-found")]
    [InlineData("--install-found Drivers")]
    [InlineData("--INSTALL-FOUND drivers")]
    [InlineData("--install-found gpu")]
    [InlineData("--install-found drivers graphics-card")]
    [InlineData("--install-found drivers --yes")]
    [InlineData("drivers --install-found")]
    [InlineData("--install-found=drivers")]
    [InlineData("--update-app 0.9.0")]
    [InlineData("--update-app drivers")]
    [InlineData("--Update-App")]
    public void ParseAppArguments_AnythingElseIsANormalStart(string arguments) =>
        Assert.Null(BackgroundCommands.ParseAppArguments(Split(arguments)));

    private static string[] Split(string arguments) => arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static FoundUpdate Driver(string id) => new(FoundKind.Driver, id, "Device", "1.0");

    [Fact]
    public void Ticks_NotifiedDevicesTicked_OthersNot()
    {
        var ticks = FoundSelection.Ticks(
            [Driver(@"PCI\VEN_8086&DEV_51F0\3&11583659&0&A3"), Driver(@"USB\VID_0BDA&PID_8771\00E04C239987")],
            [(@"pci\ven_8086&dev_51f0\3&11583659&0&a3", true), (@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897\4&1&0&0001", true)]);

        Assert.NotNull(ticks);
        Assert.Equal(2, ticks.Count);
        Assert.True(ticks[@"PCI\VEN_8086&DEV_51F0\3&11583659&0&A3"]);
        Assert.False(ticks[@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897\4&1&0&0001"]);
    }

    [Fact]
    public void Ticks_NeverAddsADeviceTheAppDidNotOffer()
    {
        var ticks = FoundSelection.Ticks([Driver(@"ROOT\EVIL\0000")], [(@"PCI\VEN_1\1", true)]);

        Assert.NotNull(ticks);
        Assert.Equal([@"PCI\VEN_1\1"], ticks.Keys);
        Assert.False(ticks[@"PCI\VEN_1\1"]);
    }

    [Fact]
    public void Ticks_NothingNotifiedForDrivers_KeepsDefaults()
    {
        Assert.Null(FoundSelection.Ticks([], [(@"PCI\VEN_1\1", true)]));
        Assert.Null(FoundSelection.Ticks([new FoundUpdate(FoundKind.GraphicsCard, @"PCI\VEN_1\1", "GPU", "1")], [(@"PCI\VEN_1\1", true)]));
    }

    [Fact]
    public void Ticks_NeverTicksARowTheAppLeavesUnticked()
    {
        // E.g. a storage controller while the storage switch is off, or an update ignored after the check ran.
        var ticks = FoundSelection.Ticks([Driver(@"PCI\VEN_8086&DEV_43D2\3&1&0&B8")], [(@"PCI\VEN_8086&DEV_43D2\3&1&0&B8", false)]);

        Assert.NotNull(ticks);
        Assert.False(ticks[@"PCI\VEN_8086&DEV_43D2\3&1&0&B8"]);
    }
}
