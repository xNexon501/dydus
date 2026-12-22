using Dydus.Core.Hardware;

namespace Dydus.Core.Gpu;

/// <summary>A graphics adapter from NVIDIA, AMD or Intel, with the PCI IDs its vendor's lookup needs.</summary>
public sealed record GpuDevice(Device Device, PciDeviceId Id)
{
    public GpuVendor Vendor => Id.Vendor!.Value;
}

public static class GpuDevices
{
    /// <summary>The display adapters in <paramref name="devices"/> that are PCI devices of a known GPU vendor, in scan order.</summary>
    public static IReadOnlyList<GpuDevice> Find(IEnumerable<Device> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return [.. devices.Select(From).OfType<GpuDevice>()];
    }

    /// <summary>
    /// The device as a GPU, or null when it is none: a display adapter that is a PCI device of a known GPU vendor.
    /// WHY the Display class: a vendor's other PCI functions (HDMI audio, USB-C controller) share its vendor ID but
    /// are not GPUs, and a virtual display adapter (Hyper-V, remote desktop) is not a PCI device at all.
    /// </summary>
    public static GpuDevice? From(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return string.Equals(device.ClassName, "Display", StringComparison.OrdinalIgnoreCase)
            && PciDeviceId.FromHardwareIds(device.HardwareIds) is { Vendor: not null } id
            ? new GpuDevice(device, id)
            : null;
    }

    /// <summary>
    /// Whether the two are different cards of one model. WHY vendor, device and revision, and not the whole hardware ID: that is
    /// what AMD's INF matches a model by, so two cards of one model from different brands share the ID the driver is put on. A
    /// revision that is not known counts as the same.
    /// </summary>
    public static bool AreTwins(GpuDevice one, GpuDevice other)
    {
        ArgumentNullException.ThrowIfNull(one);
        ArgumentNullException.ThrowIfNull(other);
        return !string.Equals(one.Device.InstanceId, other.Device.InstanceId, StringComparison.OrdinalIgnoreCase)
            && one.Id.VendorId == other.Id.VendorId
            && one.Id.DeviceId == other.Id.DeviceId
            && (one.Id.Revision is null || other.Id.Revision is null || one.Id.Revision == other.Id.Revision);
    }

    /// <summary>
    /// Whether the device is updated only with its vendor's package, never with an INF driver from Windows Update or
    /// the catalog. WHY: an INF-only display driver gets out of step with the vendor's control panel software.
    /// </summary>
    public static bool IsGpu(Device device) => From(device) is not null;
}
