using Dydus.Core.Backup;
using Dydus.Core.DriverPackages;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Backup;

public class BackupSelectionTests
{
    private const string AudioId = @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897\4&1";

    private static StorePackage Package(string published, string cls = "System") => new()
    {
        PublishedName = published,
        OriginalName = published.Replace("oem", "driver", StringComparison.Ordinal),
        Inf = DriverInf.FromFile(InfFile.Parse($"""
            [Version]
            Signature = "$WINDOWS NT$"
            Class     = {cls}
            Provider  = Contoso
            DriverVer = 01/15/2026,1.0.0.0
            """)),
        Size = 1000,
    };

    private static Device Device(string id, string? inf, string name, string? parent = null, string[]? hardwareIds = null, string[]? extensions = null) => new()
    {
        InstanceId = id,
        FriendlyName = name,
        ParentInstanceId = parent,
        HardwareIds = hardwareIds ?? [id],
        Driver = inf is null ? null : new InstalledDriver { InfPath = inf, Version = "1.0.0.0" },
        ExtensionConfigurations = [.. (extensions ?? []).Select(e => e + @":X\Y,Install,01/15/2026,1.0.0.0")],
    };

    private static Device Component(string inf, string parent, string id = @"SWD\DRIVERENUM\{1}#SVC") =>
        Device(id, inf, "Service", parent, [@"SWC\VEN_10EC&AID_0001"]);

    private static Device Gpu(string inf) => Device(@"PCI\VEN_1002&DEV_747E\1", inf, "Radeon RX 7800 XT", hardwareIds: [@"PCI\VEN_1002&DEV_747E"]) with
    {
        ClassGuid = new Guid("4d36e968-e325-11ce-bfc1-08002be10318"),
        ClassName = "Display",
    };

    [Fact]
    public void UsedPackage_IsSaved_UnusedOneIsNotMentioned()
    {
        var choice = BackupSelection.Find([Package("oem1.inf"), Package("oem2.inf")], [Device(AudioId, "oem2.inf", "Audio")], []);

        var item = Assert.Single(choice.Items);
        Assert.Equal("oem2.inf", item.Package.PublishedName);
        Assert.True(item.Connected);
        Assert.Empty(choice.Omissions);
    }

    [Fact]
    public void OnePackageForSeveralDevices_IsSavedOnce_ConnectedOnesFirst()
    {
        var choice = BackupSelection.Find(
            [Package("oem1.inf")],
            [Device(@"PCI\B", "oem1.inf", "Zeta")],
            [Device(@"PCI\A", "oem1.inf", "Alpha")]);

        var item = Assert.Single(choice.Items);
        Assert.True(item.Connected);
        Assert.Equal(["Zeta", "Alpha"], item.Devices.Select(d => d.DisplayName));
    }

    [Fact]
    public void DeviceNotConnected_IsMarked()
    {
        var choice = BackupSelection.Find([Package("oem1.inf")], [], [Device(@"USB\A", "oem1.inf", "Headset")]);

        Assert.False(Assert.Single(choice.Items).Connected);
    }

    [Fact]
    public void ExtensionAndComponents_GoWithTheirDevicesDriver()
    {
        const string first = @"SWD\DRIVERENUM\{1}#SVC";
        var choice = BackupSelection.Find(
            [Package("oem1.inf", "MEDIA"), Package("oem2.inf", "Extension"), Package("oem3.inf", "SoftwareComponent"), Package("oem4.inf", "SoftwareComponent")],
            [
                Device(AudioId, "oem1.inf", "Audio", extensions: ["oem2.inf"]),
                Component("oem3.inf", AudioId, first),
                Component("oem4.inf", first, @"SWD\DRIVERENUM\{2}#APO"), // A component under a component.
            ],
            []);

        var item = Assert.Single(choice.Items);
        Assert.Equal("oem1.inf", item.Package.PublishedName);
        Assert.Equal(["oem2.inf", "oem3.inf", "oem4.inf"], item.Addons.Select(a => a.PublishedName));
        Assert.Empty(choice.Omissions);
    }

    [Fact]
    public void AddonsOfAWindowsDriver_AreLeftOut()
    {
        var choice = BackupSelection.Find(
            [Package("oem2.inf", "Extension"), Package("oem3.inf", "SoftwareComponent")],
            [Device(@"USB\A", "wdma_usb.inf", "Headset", extensions: ["oem2.inf"]), Component("oem3.inf", @"USB\A")],
            []);

        Assert.Empty(choice.Items);
        Assert.All(choice.Omissions, o => Assert.Equal(BackupLeftOut.WindowsDriverAddon, o.Reason));
        Assert.Equal(2, choice.Omissions.Count);
    }

    [Fact]
    public void ComponentWithAnUnknownOrLoopingParent_IsLeftOut()
    {
        const string first = @"SWD\DRIVERENUM\{1}#SVC";
        const string second = @"SWD\DRIVERENUM\{2}#SVC";
        var choice = BackupSelection.Find(
            [Package("oem1.inf"), Package("oem2.inf"), Package("oem3.inf")],
            [Component("oem1.inf", second, first), Component("oem2.inf", first, second), Component("oem3.inf", @"PCI\GONE", @"SWD\DRIVERENUM\{3}#SVC")],
            []);

        Assert.Empty(choice.Items);
        Assert.Equal(3, choice.Omissions.Count);
    }

    [Fact]
    public void GraphicsCardWithItsComponents_IsLeftOut()
    {
        var gpu = Gpu("oem1.inf");
        var choice = BackupSelection.Find(
            [Package("oem1.inf", "Display"), Package("oem2.inf", "SoftwareComponent"), Package("oem3.inf", "Extension")],
            [gpu with { ExtensionConfigurations = [@"oem3.inf:X\Y,Install,01/15/2026,1.0.0.0"] }, Component("oem2.inf", gpu.InstanceId)],
            []);

        Assert.Empty(choice.Items);
        Assert.Equal(["oem1.inf", "oem2.inf", "oem3.inf"], choice.Omissions.Select(o => o.Package.PublishedName));
        Assert.All(choice.Omissions, o => Assert.Equal(BackupLeftOut.Graphics, o.Reason));
    }

    [Fact]
    public void GraphicsCardNotConnected_IsLeftOutToo()
    {
        var choice = BackupSelection.Find([Package("oem1.inf", "Display")], [], [Gpu("oem1.inf")]);

        Assert.Empty(choice.Items);
        Assert.Equal(BackupLeftOut.Graphics, Assert.Single(choice.Omissions).Reason);
    }

    [Theory]
    [InlineData(@"ROOT\PAWNIO\0000")]
    [InlineData(@"SWD\WINTUN\{1}")]
    public void SoftwareDeviceWithItsAddons_IsLeftOut(string id)
    {
        var choice = BackupSelection.Find(
            [Package("oem1.inf"), Package("oem2.inf", "Extension"), Package("oem3.inf", "SoftwareComponent")],
            [Device(id, "oem1.inf", "PawnIO", extensions: ["oem2.inf"]), Component("oem3.inf", id)],
            []);

        Assert.Empty(choice.Items);
        Assert.Equal(["oem1.inf", "oem2.inf", "oem3.inf"], choice.Omissions.Select(o => o.Package.PublishedName));
        Assert.All(choice.Omissions, o => Assert.Equal(BackupLeftOut.SoftwareDevice, o.Reason));
    }

    [Fact]
    public void PackageForAHardwareAndASoftwareDevice_IsSavedForTheHardwareOne()
    {
        var choice = BackupSelection.Find(
            [Package("oem1.inf")],
            [Device(@"ROOT\NET\0000", "oem1.inf", "Virtual adapter")],
            [Device(@"USB\A", "oem1.inf", "Adapter")]);

        var item = Assert.Single(choice.Items);
        Assert.Equal("Adapter", Assert.Single(item.Devices).DisplayName);
        Assert.False(item.Connected);
        Assert.Empty(choice.Omissions);
    }

    [Fact]
    public void Printer_IsLeftOut()
    {
        var choice = BackupSelection.Find([Package("oem1.inf", "Printer")], [Device(@"SWD\PRINTENUM\{1}", "oem1.inf", "Office printer")], []);

        Assert.Empty(choice.Items);
        Assert.Equal(BackupLeftOut.Printer, Assert.Single(choice.Omissions).Reason);
    }
}
