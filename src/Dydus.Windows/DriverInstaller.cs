using System.ComponentModel;
using System.Runtime.InteropServices;
using Dydus.Core.Drivers;
using Windows.Win32;
using Windows.Win32.Devices.DeviceAndDriverInstallation;
using Windows.Win32.Foundation;

namespace Dydus.Windows;

public enum InstallOutcome
{
    /// <summary>Windows installed the driver on at least one matching device.</summary>
    Installed,

    /// <summary>Windows found the device but ranked the new driver as not better (ERROR_NO_MORE_ITEMS).</summary>
    NotBetter,

    /// <summary>No present device has that hardware ID any more (ERROR_NO_SUCH_DEVINST).</summary>
    NoDevice,

    Failed,
}

/// <summary>Result of one PnP install call.</summary>
public sealed record InstallAttempt(InstallOutcome Outcome, bool RebootRequired, string? Error);

/// <summary>
/// Installs INF drivers the Windows PnP way. Updates use <c>UpdateDriverForPlugAndPlayDevicesW</c> without
/// <c>INSTALLFLAG_FORCE</c>, so Windows itself refuses a driver it doesn't rank as better (a second guard against
/// downgrades after DYDUŚ's own checks), and with <c>INSTALLFLAG_NONINTERACTIVE</c>, so any attempt to show UI
/// fails the call instead of putting a window in front of the user. Needs an elevated, 64-bit process.
/// </summary>
public static unsafe class DriverInstaller
{
    /// <summary>
    /// Installs <paramref name="infPath"/> (a verified package INF) on the present devices with
    /// <paramref name="hardwareId"/>. WHY that API: it is the documented way to update the driver of existing
    /// devices from a vendor folder, and it applies Windows' own driver ranking.
    /// </summary>
    public static InstallAttempt Update(string hardwareId, string infPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(hardwareId);
        ArgumentException.ThrowIfNullOrEmpty(infPath);
        RequireX64();

        BOOL reboot = false;
        bool ok;
        fixed (char* pId = hardwareId)
        fixed (char* pInf = Path.GetFullPath(infPath))
        {
            ok = PInvoke.UpdateDriverForPlugAndPlayDevices(
                HWND.Null,
                pId,
                pInf,
                UPDATEDRIVERFORPLUGANDPLAYDEVICES_FLAGS.INSTALLFLAG_NONINTERACTIVE,
                &reboot);
        }

        if (ok)
        {
            return new InstallAttempt(InstallOutcome.Installed, reboot, null);
        }

        var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
        return error switch
        {
            WIN32_ERROR.ERROR_NO_MORE_ITEMS => new InstallAttempt(InstallOutcome.NotBetter, false, null),
            WIN32_ERROR.ERROR_NO_SUCH_DEVINST => new InstallAttempt(InstallOutcome.NoDevice, false, null),
            _ => new InstallAttempt(InstallOutcome.Failed, reboot, new Win32Exception((int)error).Message + $" (0x{(uint)error:X8})"),
        };
    }

    /// <summary>
    /// Adds a verified package to the driver store without installing it on any device. Null when it is there
    /// (also when it already was), otherwise why not. WHY <c>SetupCopyOEMInfW</c>: Microsoft Learn's "Preinstalling
    /// Driver Packages" names it for exactly this, while <c>DiInstallDriverW</c> would also install the package on the
    /// devices it fits. WHY no <c>SP_COPY_NOOVERWRITE</c>: with it a package that is already there counts as an error.
    /// </summary>
    public static string? Stage(string infPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(infPath);
        RequireX64();

        // WHY: same as INSTALLFLAG_NONINTERACTIVE for an install, no Windows dialog may wait for an answer.
        var before = PInvoke.SetupSetNonInteractiveMode(true);
        try
        {
            fixed (char* pInf = Path.GetFullPath(infPath))
            {
                if (PInvoke.SetupCopyOEMInf(pInf, null, OEM_SOURCE_MEDIA_TYPE.SPOST_PATH, 0, null, 0, null, null))
                {
                    return null;
                }
            }

            int error = Marshal.GetLastPInvokeError();
            return $"{new Win32Exception(error).Message} (0x{(uint)error:X8})";
        }
        finally
        {
            PInvoke.SetupSetNonInteractiveMode(before);
        }
    }

    /// <summary>
    /// Puts a backed-up driver back on one device: the driver list is built from <paramref name="infPath"/> only
    /// (DI_ENUMSINGLEINF) for that device, the entry with <paramref name="version"/> is installed with
    /// <c>DiInstallDevice</c>. WHY this API: it is the documented one for "a specific driver on a specific device",
    /// and the only place where DYDUŚ installs an older driver on purpose. Windows still checks that the INF
    /// matches the device (the list holds compatible drivers only), so nothing is forced onto a device it doesn't fit.
    /// </summary>
    public static InstallAttempt InstallOnDevice(string instanceId, string infPath, DriverVersion version)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        ArgumentException.ThrowIfNullOrEmpty(infPath);
        RequireX64();

        using var set = PInvoke.SetupDiCreateDeviceInfoList((Guid?)null, HWND.Null);
        if (set.IsInvalid)
        {
            return Fail("SetupDiCreateDeviceInfoList");
        }

        var hdi = (HDEVINFO)set.DangerousGetHandle();
        var device = new SP_DEVINFO_DATA { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
        if (!PInvoke.SetupDiOpenDeviceInfo(set, instanceId, HWND.Null, 0, ref device))
        {
            return (WIN32_ERROR)Marshal.GetLastPInvokeError() == WIN32_ERROR.ERROR_NO_SUCH_DEVINST
                ? new InstallAttempt(InstallOutcome.NoDevice, false, null)
                : Fail("SetupDiOpenDeviceInfo");
        }

        var parameters = new SP_DEVINSTALL_PARAMS_W { cbSize = (uint)Marshal.SizeOf<SP_DEVINSTALL_PARAMS_W>() };
        if (!PInvoke.SetupDiGetDeviceInstallParams(hdi, &device, ref parameters))
        {
            return Fail("SetupDiGetDeviceInstallParams");
        }

        string fullInf = Path.GetFullPath(infPath);
        if (fullInf.Length >= parameters.DriverPath.Length)
        {
            return new InstallAttempt(InstallOutcome.Failed, false, $"INF path too long: {fullInf}");
        }

        var path = parameters.DriverPath.AsSpan();
        path.Clear();
        fullInf.AsSpan().CopyTo(path);
        parameters.Flags |= SETUP_DI_DEVICE_INSTALL_FLAGS.DI_ENUMSINGLEINF;

        // WHY: drivers for PnP devices are usually "exclude from select"; the docs say this flag is needed to list them.
        parameters.FlagsEx |= SETUP_DI_DEVICE_INSTALL_FLAGS_EX.DI_FLAGSEX_ALLOWEXCLUDEDDRVS;
        if (!PInvoke.SetupDiSetDeviceInstallParams(hdi, &device, parameters))
        {
            return Fail("SetupDiSetDeviceInstallParams");
        }

        if (!PInvoke.SetupDiBuildDriverInfoList(hdi, &device, SETUP_DI_DRIVER_TYPE.SPDIT_COMPATDRIVER))
        {
            return Fail("SetupDiBuildDriverInfoList");
        }

        try
        {
            ulong wanted = Pack(version);
            for (uint i = 0; ; i++)
            {
                var driver = new SP_DRVINFO_DATA_V2_W { cbSize = (uint)sizeof(SP_DRVINFO_DATA_V2_W) };
                if (!PInvoke.SetupDiEnumDriverInfo(hdi, &device, SETUP_DI_DRIVER_TYPE.SPDIT_COMPATDRIVER, i, &driver))
                {
                    return (WIN32_ERROR)Marshal.GetLastPInvokeError() == WIN32_ERROR.ERROR_NO_MORE_ITEMS
                        ? new InstallAttempt(InstallOutcome.Failed, false, $"{Path.GetFileName(fullInf)} has no driver {version} for this device")
                        : Fail("SetupDiEnumDriverInfo");
                }

                if (driver.DriverVersion != wanted)
                {
                    continue;
                }

                BOOL reboot = false;
                if (!PInvoke.DiInstallDevice(HWND.Null, hdi, &device, &driver, 0, &reboot))
                {
                    return Fail("DiInstallDevice");
                }

                return new InstallAttempt(InstallOutcome.Installed, reboot, null);
            }
        }
        finally
        {
            PInvoke.SetupDiDestroyDriverInfoList(hdi, &device, SETUP_DI_DRIVER_TYPE.SPDIT_COMPATDRIVER);
        }
    }

    /// <summary>Windows packs a driver version as four 16-bit parts in one 64-bit value (major in the high word).</summary>
    internal static ulong Pack(DriverVersion v) =>
        ((ulong)v.Major << 48) | ((ulong)v.Minor << 32) | ((ulong)v.Build << 16) | v.Revision;

    private static InstallAttempt Fail(string call)
    {
        int error = Marshal.GetLastPInvokeError();
        return new InstallAttempt(InstallOutcome.Failed, false, $"{call} failed: {new Win32Exception(error).Message} (0x{(uint)error:X8})");
    }

    private static void RequireX64()
    {
        // Same reason as the scanner: the SetupAPI structs are generated for the 64-bit layout.
        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("DYDUŚ must run as a 64-bit process.");
        }
    }
}
