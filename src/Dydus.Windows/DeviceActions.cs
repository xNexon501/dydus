using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Foundation;

namespace Dydus.Windows;

/// <summary>Result of one action on a device. <see cref="Error"/> is set when the action failed.</summary>
public sealed record DeviceActionResult(bool Succeeded, bool RebootRequired, string? Error)
{
    internal static DeviceActionResult Done(bool reboot) => new(true, reboot, null);

    internal static DeviceActionResult Fail(string message) => new(false, false, message);
}

/// <summary>
/// Fixes for a device that reports a problem: restart it, enable it, or uninstall it and let Windows find it again.
/// Needs an elevated, 64-bit process. None of these downloads or picks a driver: Windows chooses from the drivers
/// already in its driver store.
/// </summary>
public static unsafe class DeviceActions
{
    /// <summary>
    /// How long to wait for Windows to finish the device installs an action started. A driver install from the
    /// driver store takes seconds; the limit only keeps a stuck install from blocking the caller forever.
    /// </summary>
    private static readonly TimeSpan _installWait = TimeSpan.FromSeconds(60);

    /// <summary>The device could not be opened because Windows no longer knows it (ERROR_NO_SUCH_DEVINST).</summary>
    private static readonly DeviceActionResult _notThere = DeviceActionResult.Fail("the device is not there any more");

    /// <summary>
    /// Stops and starts the device (<c>DIF_PROPERTYCHANGE</c> with <c>DICS_PROPCHANGE</c>). WHY not DICS_STOP +
    /// DICS_START or CM_Disable/CM_Enable: the SP_PROPCHANGE_PARAMS docs say components should use DICS_PROPCHANGE
    /// for this, and it goes through the class installer like Device Manager does.
    /// </summary>
    public static DeviceActionResult Restart(string instanceId) =>
        ChangeState(instanceId, SETUP_DI_STATE_CHANGE.DICS_PROPCHANGE, SETUP_DI_PROPERTY_CHANGE_SCOPE.DICS_FLAG_CONFIGSPECIFIC);

    /// <summary>
    /// Enables a disabled device: <c>DICS_ENABLE</c> with <c>DICS_FLAG_GLOBAL</c>, then with
    /// <c>DICS_FLAG_CONFIGSPECIFIC</c> for the current hardware profile. WHY both, global first: a device can be
    /// disabled in either place, and Microsoft's devcon sample (setup/devcon, ControlCallback) enables it the same
    /// way; its comments say the global call does not mark a reboot as needed while the device is still disabled in
    /// the current profile. As in devcon, a failed global call is not an error on its own: the config-specific call
    /// that follows decides.
    /// </summary>
    public static DeviceActionResult Enable(string instanceId)
    {
        using var opened = Open(instanceId, out var hdi, out var device, out var failure);
        if (opened is null)
        {
            return failure!;
        }

        _ = CallPropertyChange(hdi, &device, SETUP_DI_STATE_CHANGE.DICS_ENABLE, SETUP_DI_PROPERTY_CHANGE_SCOPE.DICS_FLAG_GLOBAL);
        return CallPropertyChange(hdi, &device, SETUP_DI_STATE_CHANGE.DICS_ENABLE, SETUP_DI_PROPERTY_CHANGE_SCOPE.DICS_FLAG_CONFIGSPECIFIC)
            ?? Finish(hdi, &device);
    }

    /// <summary>Disables the device in every hardware profile, as Device Manager does.</summary>
    internal static DeviceActionResult Disable(string instanceId) =>
        ChangeState(instanceId, SETUP_DI_STATE_CHANGE.DICS_DISABLE, SETUP_DI_PROPERTY_CHANGE_SCOPE.DICS_FLAG_GLOBAL);

    /// <summary>
    /// Uninstalls the device (<c>DiUninstallDevice</c>, flags 0: the driver package stays in the driver store) and
    /// asks its parent bus to enumerate its children again (<c>CM_Reenumerate_DevNode</c>), so Windows finds the
    /// device as new and installs the best driver it has for it, like "Uninstall device" + "Scan for hardware
    /// changes" in Device Manager. When the device is not back after that, the whole tree is enumerated again.
    /// Root-enumerated devices must not get here: no bus reports them, so they would not come back.
    /// </summary>
    public static DeviceActionResult Reinstall(string instanceId)
    {
        using var opened = Open(instanceId, out var hdi, out var device, out var failure);
        if (opened is null)
        {
            return failure!;
        }

        // The parent is read before the device is gone; a DEVINST handle stays valid while its node is in the tree.
        var parentResult = PInvoke.CM_Get_Parent(out uint parent, device.DevInst, 0);
        if (parentResult != CONFIGRET.CR_SUCCESS)
        {
            return DeviceActionResult.Fail($"CM_Get_Parent failed ({parentResult})");
        }

        // WHY a NeedReboot pointer: with a null pointer DiUninstallDevice shows Windows' own restart dialog.
        BOOL reboot = false;
        if (!PInvoke.DiUninstallDevice(HWND.Null, hdi, &device, 0, &reboot))
        {
            return LastError("DiUninstallDevice");
        }

        // WHY no CM_REENUMERATE_RETRY_INSTALLATION: the docs say to use it with extreme caution; a removed device
        // is reported as new and installed without it.
        var reenumerated = PInvoke.CM_Reenumerate_DevNode(parent, CM_REENUMERATE_FLAGS.CM_REENUMERATE_SYNCHRONOUS);
        WaitForInstalls();
        if (!IsPresent(instanceId) && LocateRoot() is { } root)
        {
            reenumerated = PInvoke.CM_Reenumerate_DevNode(root, CM_REENUMERATE_FLAGS.CM_REENUMERATE_SYNCHRONOUS);
            WaitForInstalls();
        }

        return reenumerated == CONFIGRET.CR_SUCCESS || IsPresent(instanceId)
            ? DeviceActionResult.Done(reboot)
            : DeviceActionResult.Fail($"the device was uninstalled, but CM_Reenumerate_DevNode failed ({reenumerated}). Use \"Scan for hardware changes\" in Device Manager or restart Windows.");
    }

    /// <summary>
    /// Uninstalls a device that is not connected (<c>DiUninstallDevice</c>, flags 0), like "Uninstall device" on a
    /// greyed-out entry in Device Manager, so that the package it was installed with can be removed from the driver
    /// store. Refused for a device that is present: that one is in use. When it is connected again, Windows finds it
    /// as a new device and installs the best driver it then has.
    /// </summary>
    public static DeviceActionResult UninstallNotPresent(string instanceId)
    {
        using var opened = Open(instanceId, out var hdi, out var device, out var failure);
        if (opened is null)
        {
            // WHY done: the device is already gone, which is what was asked; e.g. uninstalling a parent device that
            // is not connected can take its child devices with it.
            return ReferenceEquals(failure, _notThere) ? DeviceActionResult.Done(false) : failure!;
        }

        if (IsPresent(instanceId))
        {
            return DeviceActionResult.Fail("the device is connected now");
        }

        return Uninstall(hdi, &device);
    }

    /// <summary>
    /// Uninstalls a device, present or not, and does not look for it again. Only for one that a driver package made itself
    /// and that goes away with it: a real one would stay without a driver until the next start. Done when it is already gone.
    /// </summary>
    public static DeviceActionResult Uninstall(string instanceId)
    {
        using var opened = Open(instanceId, out var hdi, out var device, out var failure);
        return opened is not null ? Uninstall(hdi, &device)
            : ReferenceEquals(failure, _notThere) ? DeviceActionResult.Done(false)
            : failure!;
    }

    private static DeviceActionResult Uninstall(HDEVINFO hdi, SP_DEVINFO_DATA* device)
    {
        // WHY a NeedReboot pointer: with a null pointer DiUninstallDevice shows Windows' own restart dialog.
        BOOL reboot = false;
        return PInvoke.DiUninstallDevice(HWND.Null, hdi, device, 0, &reboot)
            ? DeviceActionResult.Done(reboot)
            : LastError("DiUninstallDevice");
    }

    private static DeviceActionResult ChangeState(string instanceId, SETUP_DI_STATE_CHANGE change, SETUP_DI_PROPERTY_CHANGE_SCOPE scope)
    {
        using var opened = Open(instanceId, out var hdi, out var device, out var failure);
        if (opened is null)
        {
            return failure!;
        }

        return CallPropertyChange(hdi, &device, change, scope) ?? Finish(hdi, &device);
    }

    /// <summary>One <c>DIF_PROPERTYCHANGE</c> through the class installer. Null on success, else the failure.</summary>
    private static DeviceActionResult? CallPropertyChange(HDEVINFO hdi, SP_DEVINFO_DATA* device, SETUP_DI_STATE_CHANGE change, SETUP_DI_PROPERTY_CHANGE_SCOPE scope)
    {
        var parameters = new SP_PROPCHANGE_PARAMS
        {
            ClassInstallHeader = new SP_CLASSINSTALL_HEADER
            {
                cbSize = (uint)sizeof(SP_CLASSINSTALL_HEADER),
                InstallFunction = DI_FUNCTION.DIF_PROPERTYCHANGE,
            },
            StateChange = change,
            Scope = scope,

            // 0 = the current hardware profile.
            HwProfile = 0,
        };

        // The header's cbSize is the header's size; the size argument is the whole buffer (SetupDiSetClassInstallParams docs).
        if (!PInvoke.SetupDiSetClassInstallParams(hdi, device, &parameters.ClassInstallHeader, (uint)sizeof(SP_PROPCHANGE_PARAMS)))
        {
            return LastError("SetupDiSetClassInstallParams");
        }

        return PInvoke.SetupDiCallClassInstaller(DI_FUNCTION.DIF_PROPERTYCHANGE, hdi, device)
            ? null
            : LastError("SetupDiCallClassInstaller");
    }

    /// <summary>Waits for the installs the change started and reads whether Windows has to restart to finish it.</summary>
    private static DeviceActionResult Finish(HDEVINFO hdi, SP_DEVINFO_DATA* device)
    {
        WaitForInstalls();

        // The SetupDiCallClassInstaller docs: after success, DI_NEEDREBOOT or DI_NEEDRESTART in the install params
        // means Windows has to restart to finish (e.g. the device could not be stopped because it is in use).
        var install = new SP_DEVINSTALL_PARAMS_W { cbSize = (uint)Marshal.SizeOf<SP_DEVINSTALL_PARAMS_W>() };
        bool reboot = PInvoke.SetupDiGetDeviceInstallParams(hdi, device, ref install)
            && (install.Flags & (SETUP_DI_DEVICE_INSTALL_FLAGS.DI_NEEDREBOOT | SETUP_DI_DEVICE_INSTALL_FLAGS.DI_NEEDRESTART)) != 0;
        return DeviceActionResult.Done(reboot);
    }

    /// <summary>Opens one device in a new device information set. Null (and <paramref name="failure"/>) when it can't.</summary>
    private static SetupDiDestroyDeviceInfoListSafeHandle? Open(string instanceId, out HDEVINFO hdi, out SP_DEVINFO_DATA device, out DeviceActionResult? failure)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        // Same reason as the scanner: the SetupAPI structs are generated for the 64-bit layout.
        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("DYDUŚ must run as a 64-bit process.");
        }

        hdi = default;
        device = new SP_DEVINFO_DATA { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
        var set = PInvoke.SetupDiCreateDeviceInfoList((Guid?)null, HWND.Null);
        if (set.IsInvalid)
        {
            failure = LastError("SetupDiCreateDeviceInfoList");
            set.Dispose();
            return null;
        }

        if (!PInvoke.SetupDiOpenDeviceInfo(set, instanceId, HWND.Null, 0, ref device))
        {
            var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            failure = error == WIN32_ERROR.ERROR_NO_SUCH_DEVINST
                ? _notThere
                : DeviceActionResult.Fail($"SetupDiOpenDeviceInfo failed: {Describe(error)}");
            set.Dispose();
            return null;
        }

        hdi = (HDEVINFO)set.DangerousGetHandle();
        failure = null;
        return set;
    }

    /// <summary>
    /// Has Windows look again for what belongs to a device ("Scan for hardware changes", for this one device) and waits until
    /// what it found is installed. Restarts nothing.
    /// </summary>
    public static void FindChildren(string instanceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        fixed (char* id = instanceId)
        {
            if (PInvoke.CM_Locate_DevNode(out uint device, id, CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL) == CONFIGRET.CR_SUCCESS)
            {
                // The result is not needed: the caller looks whether the device it waits for is there.
                _ = PInvoke.CM_Reenumerate_DevNode(device, CM_REENUMERATE_FLAGS.CM_REENUMERATE_SYNCHRONOUS);
                WaitForInstalls();
            }
        }
    }

    /// <summary>
    /// Waits until Windows has no device installs pending (<c>CM_WaitNoPendingInstallEvents</c>), up to a minute.
    /// WHY: re-enumeration returns before the new device's driver is installed, so the device's status read right
    /// after would still be the one from before the install.
    /// The header maps CM_WaitNoPendingInstallEvents to CMP_WaitNoPendingInstallEvents, the name setupapi.dll exports.
    /// The result is not needed: after a timeout or a failure the caller reads the device's status as it is then.
    /// </summary>
    public static void WaitForInstalls() => _ = PInvoke.CMP_WaitNoPendingInstallEvents((uint)_installWait.TotalMilliseconds);

    private static bool IsPresent(string instanceId)
    {
        fixed (char* id = instanceId)
        {
            return PInvoke.CM_Locate_DevNode(out _, id, CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL) == CONFIGRET.CR_SUCCESS;
        }
    }

    /// <summary>The root of the device tree (a null device ID, per the CM_Locate_DevNode docs).</summary>
    private static uint? LocateRoot() =>
        PInvoke.CM_Locate_DevNode(out uint root, (char*)null, CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL) == CONFIGRET.CR_SUCCESS
            ? root
            : null;

    private static DeviceActionResult LastError(string call) =>
        DeviceActionResult.Fail($"{call} failed: {Describe((WIN32_ERROR)Marshal.GetLastPInvokeError())}");

    private static string Describe(WIN32_ERROR error) => $"{new Win32Exception((int)error).Message} (0x{(uint)error:X8})";
}
