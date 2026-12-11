using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Offline;

namespace Dydus.Core.Tests.Offline;

public class NetworkAdaptersTests
{
    [Fact]
    public void NetClassDevice_IsANetworkAdapter() =>
        Assert.True(NetworkAdapters.IsNetworkAdapter(new Device
        {
            InstanceId = @"PCI\VEN_10EC&DEV_8168&SUBSYS_86771043&REV_15\01000000684CE00000",
            ClassGuid = RealtekLan.NetClass,
            HardwareIds = [@"PCI\VEN_10EC&DEV_8168&SUBSYS_86771043&REV_15"],
        }));

    [Fact]
    public void CardWithoutDriver_IsRecognisedByItsPciClassCode() =>
        // Right after a Windows install: no setup class yet, only the PCI class code says "network controller".
        Assert.True(NetworkAdapters.IsNetworkAdapter(new Device
        {
            InstanceId = @"PCI\VEN_8086&DEV_2723&SUBSYS_00848086&REV_1A\4&2A5B4E8B&0&00E4",
            HardwareIds = [@"PCI\VEN_8086&DEV_2723&SUBSYS_00848086&REV_1A"],
            CompatibleIds = [@"PCI\VEN_8086&DEV_2723&REV_1A", @"PCI\VEN_8086&CC_028000", @"PCI\CC_028000", @"PCI\CC_0280"],
            ProblemCode = 28,
        }));

    [Fact]
    public void OtherPciDevice_IsNotANetworkAdapter() =>
        Assert.False(NetworkAdapters.IsNetworkAdapter(new Device
        {
            InstanceId = @"PCI\VEN_8086&DEV_A0C8&SUBSYS_0A1F1028&REV_20\3&11583659&0&FB",
            HardwareIds = [@"PCI\VEN_8086&DEV_A0C8&SUBSYS_0A1F1028&REV_20"],
            CompatibleIds = [@"PCI\VEN_8086&CC_040300", @"PCI\CC_040300", @"PCI\CC_0403"],
        }));
}
