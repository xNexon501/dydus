using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Core.Tests.Hardware;

public class DeviceIdNamesTests
{
    private static Device Dev(params string[] ids) => new() { InstanceId = ids[0] + @"\1", HardwareIds = [ids[0]], CompatibleIds = ids[1..] };

    /// <summary>IDs as Windows gives them (dev PC, 2026-12-23), the Intel ones for devices that have no driver on a fresh Windows.</summary>
    [Theory]
    [InlineData(@"PCI\VEN_8086&DEV_2725&SUBSYS_00208086&REV_1A", @"PCI\CC_0280", DeviceKind.Network, "Intel")]
    [InlineData(@"PCI\VEN_10EC&DEV_8168&SUBSYS_E0001458&REV_16", @"PCI\VEN_10EC&CC_020000", DeviceKind.Network, "Realtek")]
    [InlineData(@"PCI\VEN_8086&DEV_43E0&SUBSYS_1C3A1458&REV_11", @"PCI\CC_0780", DeviceKind.System, "Intel")]
    [InlineData(@"PCI\VEN_8086&DEV_43A3&SUBSYS_50011458&REV_11", @"PCI\CC_0C05", DeviceKind.System, "Intel")]
    [InlineData(@"PCI\VEN_1002&DEV_73A6&SUBSYS_73A61002&REV_00", @"PCI\CC_0C03", DeviceKind.Usb, "AMD")]
    [InlineData(@"PCI\VEN_15B7&DEV_501A&SUBSYS_501A15B7&REV_00", @"PCI\CC_0108", DeviceKind.Storage, "Western Digital")]
    [InlineData(@"PCI\VEN_1022&DEV_1649&SUBSYS_16491022", @"PCI\CC_1080", DeviceKind.System, "AMD")]
    [InlineData(@"PCI\VEN_8086&DEV_51CB", @"PCI\CC_0480", DeviceKind.Other, "Intel")]
    [InlineData(@"PCI\VEN_DEAD&DEV_0001", @"PCI\CC_0403", DeviceKind.Audio, null)]
    [InlineData(@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1458A194&REV_1004", @"HDAUDIO\FUNC_01", DeviceKind.Audio, "Realtek")]
    [InlineData(@"HDAUDIO\FUNC_02&VEN_14F1&DEV_2C06", @"HDAUDIO\FUNC_02", DeviceKind.Other, "Conexant")]
    [InlineData(@"USB\VID_8087&PID_0032&REV_0000", @"USB\Class_E0&SubClass_01&Prot_01", DeviceKind.Bluetooth, "Intel")]
    [InlineData(@"USB\VID_0BDA&PID_8153&REV_3100", @"USB\Class_FF&SubClass_FF&Prot_00", DeviceKind.Other, "Realtek")]
    [InlineData(@"USB\VID_046D&PID_085E&MI_00", @"USB\Class_0e&SubClass_03&Prot_00", DeviceKind.Camera, "Logitech")]
    [InlineData(@"USB\VID_DEAD&PID_0001", @"USB\COMPOSITE", DeviceKind.Other, null)]
    [InlineData(@"ACPI\VEN_INT&DEV_34C6", @"ACPI\INT34C6", DeviceKind.Other, "Intel")]
    [InlineData(@"ACPI\INTC1051", @"*INTC1051", DeviceKind.Other, "Intel")]
    [InlineData(@"ACPI\10EC5682", @"*10EC5682", DeviceKind.Other, "Realtek")]
    [InlineData(@"ACPI\VEN_PNP&DEV_0C02", @"ACPI\PNP0C02", DeviceKind.Other, null)]
    [InlineData(@"ACPI\ThermalZone", @"*ThermalZone", DeviceKind.Other, null)]
    [InlineData(@"BTHENUM\{0000110b}", @"BTHENUM\x", DeviceKind.Other, null)]
    public void Of(string id, string compatible, DeviceKind kind, string? maker) => Assert.Equal((kind, maker), DeviceIdNames.Of(Dev(id, compatible)));

    [Fact]
    public void Of_NoIds() => Assert.Equal((DeviceKind.Other, null), DeviceIdNames.Of(new Device { InstanceId = "X" }));

    /// <summary>Every device of a real PC whose class says what it is: the IDs must not say something else.</summary>
    [Fact]
    public void Of_AgreesWithTheClassesOfARealPc()
    {
        var wrong = FixtureDumps.Load(FixtureDumps.DevPc).Devices
            .Select(d => (d.DisplayName, d.ClassName, d.InstanceId, ByClass: DeviceKinds.Of(d.ClassGuid), ById: DeviceIdNames.Of(d).Kind))
            .Where(d => d.ByClass != DeviceKind.Other && d.ById != DeviceKind.Other && d.ByClass != d.ById)

            // Windows' own HD Audio bus driver is in the class of the chipset.
            .Where(d => !(d.ById == DeviceKind.Audio && d.ByClass == DeviceKind.System));
        Assert.Empty(wrong);
    }

    [Theory]
    [InlineData(@"PCI\VEN_8086&DEV_51CB&SUBSYS_15741025&REV_01", "VEN_8086&DEV_51CB")]
    [InlineData(@"USB\VID_0BDA&PID_8153&REV_3100", "VID_0BDA&PID_8153")]
    [InlineData(@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1458A194", "VEN_10EC&DEV_0897")]
    [InlineData(@"ACPI\ACER0001", @"ACPI\ACER0001")]
    [InlineData(@"ACPI\VEN_INT&DEV_34C6", @"ACPI\INT34C6")]
    [InlineData(@"ACPI\VEN_INTC&DEV_1056&SUBSYS_1", @"ACPI\INTC1056")]
    public void SearchTerm_IsTheChip(string id, string term) => Assert.Equal(term, DeviceIdNames.SearchTerm(Dev(id)));

    [Fact]
    public void Naming_WithoutADriverAndAnOffer_ComesFromTheIds()
    {
        var wifi = Dev(@"PCI\VEN_14C3&DEV_0616", @"PCI\CC_0280") with { Description = "Network Controller" };
        Assert.Equal(new DeviceNaming("Network Controller", DeviceKind.Network, "MediaTek"), PackageNames.NamingOf(wifi, null));

        var unknown = Dev(@"ACPI\ACER0001");
        Assert.Equal(new DeviceNaming(null, DeviceKind.Other, "Acer"), PackageNames.NamingOf(unknown, null));

        // With a driver a device has its real name.
        var named = wifi with { FriendlyName = "MediaTek Wi-Fi 6E", Driver = new InstalledDriver { Version = "1.0" } };
        Assert.Equal(new DeviceNaming("MediaTek Wi-Fi 6E"), PackageNames.NamingOf(named, null));
    }
}
