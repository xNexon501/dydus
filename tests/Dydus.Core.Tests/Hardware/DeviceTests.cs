using Dydus.Core.Hardware;

namespace Dydus.Core.Tests.Hardware;

public class DeviceTests
{
    [Fact]
    public void DisplayName_PrefersFriendlyName()
    {
        var device = new Device { InstanceId = "X\\Y\\0", FriendlyName = "Speakers (Realtek(R) Audio)", Description = "Speakers" };

        Assert.Equal("Speakers (Realtek(R) Audio)", device.DisplayName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void DisplayName_FallsBackToDescription(string? friendlyName)
    {
        var device = new Device { InstanceId = "X\\Y\\0", FriendlyName = friendlyName, Description = "PCI Device" };

        Assert.Equal("PCI Device", device.DisplayName);
    }

    [Fact]
    public void DisplayName_WithoutAnyName_IsUnknownDevice()
    {
        Assert.Equal("Unknown device", new Device { InstanceId = "X\\Y\\0" }.DisplayName);
    }

    [Fact]
    public void StatusText_WithProblem_DescribesCode()
    {
        var device = new Device { InstanceId = "X\\Y\\0", StatusFlags = 0x400, ProblemCode = ProblemCodes.FailedInstall };

        Assert.Equal("Code 28: drivers are not installed", device.StatusText);
    }

    [Fact]
    public void StatusText_WithoutProblem_IsOk()
    {
        Assert.Equal("OK", new Device { InstanceId = "X\\Y\\0", StatusFlags = 0x180200A }.StatusText);
    }

    [Fact]
    public void StatusText_WithoutStatus_IsUnknown()
    {
        Assert.Equal("Unknown", new Device { InstanceId = "X\\Y\\0" }.StatusText);
    }

    [Fact]
    public void ExtensionInfs_ArePublishedNamesBeforeTheColon_JunkSkipped()
    {
        // First entry as read on a real PC (SteelSeries mouse, Windows 11).
        var device = new Device
        {
            InstanceId = "X\\Y\\0",
            ExtensionConfigurations =
            [
                @"oem29.inf:USB\VID_1038&PID_1722,DeviceExtension_Install,11/18/2025,1.0.17.0",
                " oem81.inf :USB\\VID_1038",
                "no colon here",
                ":starts with colon",
                "notaninf:USB\\X",
            ],
        };

        Assert.Equal(["oem29.inf", "oem81.inf"], device.ExtensionInfs);
    }

    [Theory]
    [InlineData("oem5.inf", true)]
    [InlineData("OEM29.INF", true)]
    [InlineData("oem6.inf", false)]
    [InlineData("oem2.inf", false)]
    public void UsesInf_CoversDriverAndExtensions(string published, bool expected)
    {
        var device = new Device
        {
            InstanceId = "X\\Y\\0",
            Driver = new InstalledDriver { InfPath = @"C:\Windows\INF\oem5.inf" },
            ExtensionConfigurations = [@"oem29.inf:USB\VID_1038&PID_1722,DeviceExtension_Install,11/18/2025,1.0.17.0"],
        };

        Assert.Equal(expected, device.UsesInf(published));
    }
}
