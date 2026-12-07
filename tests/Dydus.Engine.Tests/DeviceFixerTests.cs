using Dydus.Core.Hardware;
using Dydus.Windows;

namespace Dydus.Engine.Tests;

public class DeviceFixerTests
{
    private static readonly DeviceActionResult _ok = new(true, false, null);

    private static Device Device(uint? problem) => new() { InstanceId = @"USB\X\1", FriendlyName = "X", StatusFlags = 0, ProblemCode = problem };

    [Fact]
    public void Interpret_NoProblemAfterwards_Works()
    {
        var outcome = DeviceFixer.Interpret(_ok, Device(null), false);

        Assert.Equal(DeviceFixResult.Works, outcome.Result);
        Assert.Null(outcome.Message);
    }

    [Fact]
    public void Interpret_ProblemLeft_StillProblemWithStatus()
    {
        var outcome = DeviceFixer.Interpret(_ok, Device(43), false);

        Assert.Equal(DeviceFixResult.StillProblem, outcome.Result);
        Assert.Equal("Code 43: device reported a problem", outcome.Message);
    }

    [Fact]
    public void Interpret_RebootFromTheAction_RestartWindows()
    {
        var outcome = DeviceFixer.Interpret(_ok with { RebootRequired = true }, Device(null), false);

        Assert.Equal(DeviceFixResult.RestartWindows, outcome.Result);
    }

    [Fact]
    public void Interpret_DeviceNeedsRestart_RestartWindowsEvenWithAProblemCode()
    {
        var outcome = DeviceFixer.Interpret(_ok, Device(14), true);

        Assert.Equal(DeviceFixResult.RestartWindows, outcome.Result);
    }

    [Fact]
    public void Interpret_DeviceGone_NotBack()
    {
        var outcome = DeviceFixer.Interpret(_ok, null, false);

        Assert.Equal(DeviceFixResult.NotBack, outcome.Result);
        Assert.Null(outcome.Device);
    }

    [Fact]
    public void Interpret_DeviceGoneButRebootPending_RestartWindows()
    {
        // An uninstall that Windows finishes only at restart: the device comes back then.
        var outcome = DeviceFixer.Interpret(_ok with { RebootRequired = true }, null, false);

        Assert.Equal(DeviceFixResult.RestartWindows, outcome.Result);
    }

    [Fact]
    public void Interpret_Failed_KeepsErrorAndCurrentDevice()
    {
        var device = Device(43);
        var outcome = DeviceFixer.Interpret(new DeviceActionResult(false, false, "SetupDiCallClassInstaller failed"), device, false);

        Assert.Equal(DeviceFixResult.Failed, outcome.Result);
        Assert.Equal("SetupDiCallClassInstaller failed", outcome.Message);
        Assert.Same(device, outcome.Device);
    }

    [Fact]
    public void WhileConfiguring_Code56ThenWorks_ReadsAgainUntilItWorks()
    {
        var reads = new Queue<Device?>([Device(56), Device(56), Device(null)]);
        int waits = 0;

        var device = DeviceFixer.WhileConfiguring(reads.Dequeue, _ => waits++);

        Assert.Null(device!.ProblemCode);
        Assert.Equal(2, waits);
    }

    [Fact]
    public void WhileConfiguring_OtherProblemOrGone_NoWait()
    {
        int waits = 0;

        Assert.Equal(43u, DeviceFixer.WhileConfiguring(() => Device(43), _ => waits++)!.ProblemCode);
        Assert.Null(DeviceFixer.WhileConfiguring(() => null, _ => waits++));
        Assert.Equal(0, waits);
    }

    [Fact]
    public void WhileConfiguring_StaysCode56_StopsAfterTheLastTry()
    {
        int reads = 0;

        var device = DeviceFixer.WhileConfiguring(() => { reads++; return Device(56); }, _ => { }, tries: 4);

        Assert.Equal(56u, device!.ProblemCode);
        Assert.Equal(4, reads);
    }

    private static InstalledDriver Driver(string inf, string version, string provider) =>
        new() { InfPath = inf, Version = version, Provider = provider };

    [Fact]
    public void DriverChanged_SameDriver_False()
    {
        Assert.False(DeviceFixer.DriverChanged(Driver("oem12.inf", "1.0", "Realtek"), Driver("OEM12.INF", "1.0", "Realtek")));
    }

    [Theory]
    [InlineData("oem13.inf", "1.0", "Realtek")]
    [InlineData("oem12.inf", "1.1", "Realtek")]
    [InlineData("oem12.inf", "1.0", "Microsoft")]
    public void DriverChanged_OtherPackageVersionOrProvider_True(string inf, string version, string provider)
    {
        Assert.True(DeviceFixer.DriverChanged(Driver("oem12.inf", "1.0", "Realtek"), Driver(inf, version, provider)));
    }

    [Fact]
    public void DriverChanged_NothingToCompare_False()
    {
        Assert.False(DeviceFixer.DriverChanged(null, Driver("oem12.inf", "1.0", "Realtek")));
        Assert.False(DeviceFixer.DriverChanged(Driver("oem12.inf", "1.0", "Realtek"), null));
    }

    [Fact]
    public void Describe_ProviderVersionAndInfName()
    {
        Assert.Equal("Realtek 6.0.9764.1 (oem12.inf)", DeviceFixer.Describe(Driver(@"C:\Windows\INF\oem12.inf", "6.0.9764.1", "Realtek")));
        Assert.Equal("(hdaudio.inf)", DeviceFixer.Describe(new InstalledDriver { InfPath = "hdaudio.inf" }));
    }
}
