using global::Windows.Win32;
using global::Windows.Win32.Devices.DeviceAndDriverInstallation;
using global::Windows.Win32.System.Registry;
using Microsoft.Win32;

namespace Dydus.Windows;

/// <summary>A device's driver (software) key, where vendor drivers keep their own values.</summary>
public static class DriverKey
{
    /// <summary>Values longer than this are not a version string and are ignored.</summary>
    private const int MaxValueLength = 1024;

    /// <summary>
    /// A string value from the driver key of the present device <paramref name="instanceId"/>, e.g. AMD's
    /// <c>ReleaseVersion</c>. Null when the device, the key or the value isn't there, or the value isn't a string.
    /// </summary>
    public static string? ReadString(string instanceId, string valueName)
    {
        ArgumentException.ThrowIfNullOrEmpty(valueName);
        using var key = Open(instanceId, writable: false);
        return key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string { Length: > 0 and <= MaxValueLength } value
            ? value.Trim()
            : null;
    }

    /// <summary>The driver key of the present device <paramref name="instanceId"/>, or null when there is none.</summary>
    internal static unsafe RegistryKey? Open(string instanceId, bool writable)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        CONFIGRET located;
        uint devInst;
        fixed (char* id = instanceId)
        {
            // CM_LOCATE_DEVNODE_NORMAL: present devices only, like the scan.
            located = PInvoke.CM_Locate_DevNode(out devInst, id, CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL);
        }

        if (located != CONFIGRET.CR_SUCCESS)
        {
            return null;
        }

        // WHY OpenExisting: OpenAlways would create a missing key, and a device without one has no driver.
        var opened = PInvoke.CM_Open_DevNode_Key(
            devInst,
            (uint)(writable ? REG_SAM_FLAGS.KEY_READ | REG_SAM_FLAGS.KEY_WRITE : REG_SAM_FLAGS.KEY_READ),
            0,
            PInvoke.RegDisposition_OpenExisting,
            out var handle,
            PInvoke.CM_REGISTRY_SOFTWARE);
        if (opened != CONFIGRET.CR_SUCCESS || handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        return RegistryKey.FromHandle(handle);
    }
}
