using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Core.Offline;

/// <summary>Which devices are network adapters, the ones a PC without internet needs first.</summary>
public static class NetworkAdapters
{
    /// <summary>
    /// A network adapter: in the network adapter setup class, or a PCI device whose class code says network controller
    /// (base class 02: Ethernet, Wi-Fi, ...). WHY the class code: right after a Windows install a card without a driver
    /// has no setup class yet (Device Manager lists it under "Other devices"), but PCI's compatible IDs always carry
    /// <c>PCI\CC_02xxxx</c>.
    /// </summary>
    public static bool IsNetworkAdapter(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.ClassGuid == RealtekLan.NetClass
            || device.CompatibleIds.Any(id => id.StartsWith(@"PCI\CC_02", StringComparison.OrdinalIgnoreCase));
    }
}
