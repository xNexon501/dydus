using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Core.Tests.Drivers;

public class PackageNamesTests
{
    private static DriverCandidate Package(string title, string? sourceClass = null) => new()
    {
        Source = "Microsoft Update Catalog",
        Id = "1",
        Title = title,
        Version = new DriverVersion(1, 0, 0, 0),
        Date = new DateOnly(2026, 1, 1),
        Class = sourceClass,
    };

    [Theory]
    [InlineData("INTEL - System - 10.1.45.9", "OtherHardware", DeviceKind.System)]
    [InlineData("Intel - net - 24.40.0.4", "Networking", DeviceKind.Network)]
    [InlineData("Realtek Semiconductor Corp. - MEDIA - 6.0.9982.1", "Sound", DeviceKind.Audio)]
    [InlineData("Intel Corporation - HDC - 18.37.6.1010", "Storage", DeviceKind.Storage)]
    [InlineData("Intel - SoftwareComponent - 1.75.0.1", "OtherHardware", DeviceKind.Component)]
    [InlineData("Intel System Driver Update (2603.9.4.0)", "OtherHardware", DeviceKind.System)]
    [InlineData("Intel Corporation Bluetooth Driver Update (24.80.0.2)", "OtherHardware", DeviceKind.Bluetooth)]
    [InlineData("Realtek Semiconductor Corp. MEDIA Driver Update (6.0.9982.1)", "Sound", DeviceKind.Audio)]
    [InlineData("Maker - with a dash - Net - 1.0.0.0", null, DeviceKind.Network)]
    public void KindOf_TheClassInTheTitleWins(string title, string? sourceClass, DeviceKind expected) =>
        Assert.Equal(expected, PackageNames.KindOf(Package(title, sourceClass)));

    [Theory]
    [InlineData("Realtek driver update for Realtek High Definition Audio", "Sound", DeviceKind.Audio)]
    [InlineData("Something - Unheard - 1.0.0.0", "Networking", DeviceKind.Network)]
    [InlineData("Intel - Net", "OtherHardware", DeviceKind.Other)]
    [InlineData("Something else", null, DeviceKind.Other)]
    public void KindOf_FallsBackToTheSourcesField(string title, string? sourceClass, DeviceKind expected) =>
        Assert.Equal(expected, PackageNames.KindOf(Package(title, sourceClass)));

    [Theory]
    [InlineData("Realtek Semiconductor Corp.", "Realtek")]
    [InlineData("Intel Corporation", "Intel")]
    [InlineData("INTEL", "Intel")]
    [InlineData("Intel(R) Corporation", "Intel")]
    [InlineData("MediaTek, Inc.", "MediaTek")]
    [InlineData("ASMedia Technology Inc", "ASMedia")]
    [InlineData("Samsung Electronics Co., Ltd", "Samsung")]
    [InlineData("Advanced Micro Devices, Inc.", "AMD")]
    [InlineData("Western Digital Technologies", "Western Digital")]
    [InlineData("ASUS", "ASUS")]
    [InlineData("Technology", "Technology")]
    public void ShortMaker_LeavesOutWhatIsNotTheName(string provider, string expected) =>
        Assert.Equal(expected, PackageNames.ShortMaker(provider));

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData(",")]
    public void ShortMaker_None(string? provider) => Assert.Null(PackageNames.ShortMaker(provider));
}
