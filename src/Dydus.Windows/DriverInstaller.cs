using System.ComponentModel;
using System.Runtime.InteropServices;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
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
    /// devices from a vendor folder, and it applies Windows' own driver ranking. WHY not when one of the devices is
    /// disabled: it enables and starts that device (seen on Windows 11, the docs don't say it), and whoever disabled
    /// it did so on purpose. See <see cref="UpdateDisabled"/>.
    /// </summary>
    /// <param name="devices">The present devices when the caller has just read them; null reads them here.</param>
    public static InstallAttempt Update(string hardwareId, string infPath, IReadOnlyList<Device>? devices = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(hardwareId);
        ArgumentException.ThrowIfNullOrEmpty(infPath);
        RequireX64();

        if (devices is null && Scan(out devices) is { } failure)
        {
            return failure;
        }

        var matching = Matching(devices, hardwareId);
        return matching.Any(d => d.ProblemCode == ProblemCodes.Disabled)
            ? UpdateDisabled(infPath, [.. devices.Except(matching)])
            : UpdateAll(hardwareId, infPath);
    }

    /// <summary>The present devices. Returns why they could not be read, or null: callers expect a result, not an exception.</summary>
    private static InstallAttempt? Scan(out IReadOnlyList<Device> devices)
    {
        try
        {
            devices = DeviceScanner.Scan();
            return null;
        }
        catch (Win32Exception ex)
        {
            devices = [];
            return new InstallAttempt(InstallOutcome.Failed, false, $"not installed: the devices could not be read: {ex.Message}");
        }
    }

    /// <summary>The devices <c>UpdateDriverForPlugAndPlayDevicesW</c> would pick for this ID.</summary>
    internal static IReadOnlyList<Device> Matching(IEnumerable<Device> devices, string hardwareId) =>
        [.. devices.Where(d => d.HardwareIds.Concat(d.CompatibleIds).Contains(hardwareId, StringComparer.OrdinalIgnoreCase))];

    /// <summary>
    /// The update when a matching device is disabled, with <c>DiInstallDriverW</c>: the one call that installs the
    /// driver and leaves the device disabled (seen on Windows 11; <c>DiInstallDevice</c> starts it too). It takes no
    /// hardware ID and updates every device the INF fits better, so it is refused when that would change one of
    /// <paramref name="others"/>, which nobody picked.
    /// </summary>
    private static InstallAttempt UpdateDisabled(string infPath, IReadOnlyList<Device> others)
    {
        foreach (var other in others)
        {
            if (IsBetter(other.InstanceId, infPath, out bool better) is { } failure)
            {
                return failure;
            }

            if (better)
            {
                return new InstallAttempt(
                    InstallOutcome.Failed,
                    false,
                    $"not installed: the device is disabled, and the same package would also update {other.DisplayName}. Enable the device first.");
            }
        }

        return InstallPackage(infPath);
    }

    /// <summary>
    /// Installs a verified extension INF on the present devices with the offer's matched ID; their drivers stay. An
    /// extension older than the applied one or the same is refused (<see cref="InstallOutcome.NotBetter"/>). WHY
    /// <c>UpdateDriverForPlugAndPlayDevicesW</c>: seen on Windows 11, it applies the INF (an INF only added to the
    /// driver store never is) over the driver the device has, while <c>DiInstallDriverW</c> also installs the best
    /// driver of the whole driver store, which takes back a rollback. WHY not when one of the devices is disabled: see
    /// <see cref="Update"/>; then it is <c>DiInstallDriverW</c>, and only when no driver would change.
    /// </summary>
    public static InstallAttempt InstallExtension(DriverOffer offer, string infPath)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentException.ThrowIfNullOrEmpty(infPath);
        RequireX64();

        if (Scan(out var devices) is { } failure)
        {
            return failure;
        }

        if (!Matching(devices, offer.MatchedId).Any(d => d.ProblemCode == ProblemCodes.Disabled))
        {
            return UpdateAll(offer.MatchedId, infPath);
        }

        foreach (var device in offer.Candidate.HardwareIds.SelectMany(id => Matching(devices, id)).DistinctBy(d => d.InstanceId))
        {
            if (IsBetter(device.InstanceId, null, out bool better) is { } unread)
            {
                return unread;
            }

            if (better)
            {
                return new InstallAttempt(
                    InstallOutcome.Failed,
                    false,
                    $"not installed: the device is disabled, and Windows would also change the driver of {device.DisplayName}. Enable the device first.");
            }
        }

        return InstallPackage(infPath);
    }

    /// <summary>
    /// Adds a verified package to the driver store and installs it on the devices it fits, if any. No such device is no
    /// error here: the package may only make one.
    /// </summary>
    public static InstallAttempt AddPackage(string infPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(infPath);
        RequireX64();
        return Stage(infPath) is { } error ? new InstallAttempt(InstallOutcome.Failed, false, error) : InstallPackage(infPath);
    }

    private static InstallAttempt InstallPackage(string infPath)
    {
        // WHY: same as INSTALLFLAG_NONINTERACTIVE, which DiInstallDriverW doesn't have.
        var before = PInvoke.SetupSetNonInteractiveMode(true);
        try
        {
            BOOL reboot = false;
            fixed (char* pInf = Path.GetFullPath(infPath))
            {
                if (PInvoke.DiInstallDriver(HWND.Null, pInf, 0, &reboot))
                {
                    return new InstallAttempt(InstallOutcome.Installed, reboot, null);
                }
            }

            return (WIN32_ERROR)Marshal.GetLastPInvokeError() == WIN32_ERROR.ERROR_NO_MORE_ITEMS
                ? new InstallAttempt(InstallOutcome.NotBetter, false, null)
                : Fail("DiInstallDriver");
        }
        finally
        {
            PInvoke.SetupSetNonInteractiveMode(before);
        }
    }

    private static InstallAttempt UpdateAll(string hardwareId, string infPath)
    {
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
            _ => new InstallAttempt(InstallOutcome.Failed, reboot, Text((int)error)),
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

            return Text(Marshal.GetLastPInvokeError());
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
    /// and the only place where DYDUŚ puts an older driver of the same maker on, on purpose. Windows still checks that the INF
    /// matches the device (the list holds compatible drivers only), so nothing is forced onto a device it doesn't fit.
    /// WHY a disabled device is disabled again afterwards: the call enables it, and the one that doesn't
    /// (<c>DiInstallDriverW</c>) can't put an older driver on a single device. The driver that starts for a moment is
    /// one this PC already ran. When disabling fails, the attempt is still installed, with that in its error.
    /// WHY the extension INFs are applied again: the call takes them off the device (seen on Windows 11), and Windows
    /// doesn't put them back by itself.
    /// </summary>
    public static InstallAttempt InstallOnDevice(string instanceId, string infPath, DriverVersion version)
    {
        if (Scan(out var devices) is { } failure)
        {
            return failure;
        }

        var before = devices.FirstOrDefault(d => string.Equals(d.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase));
        ulong wanted = Pack(version);
        ArgumentException.ThrowIfNullOrEmpty(infPath);
        var attempt = OnDevice(instanceId, (set, device) =>
        {
            if (ListDrivers(set, device, DriverList.Available, infPath, out var drivers) is { } failure)
            {
                return failure;
            }

            // WHY the best of them: one INF can list the device twice, for its exact board and for the chip in general, each with
            // settings of its own, and the list comes in no documented order (seen with a Realtek network adapter: the first
            // one was the general one).
            var fitting = drivers.Where(d => d.Info.DriverVersion == wanted).ToList();
            if (fitting.Count > 0)
            {
                return Install(set, device, fitting.MinBy(d => d.Order).Info);
            }

            return new InstallAttempt(InstallOutcome.Failed, false, $"{Path.GetFileName(infPath)} has no driver {version} for this device");
        });
        if (before is null || attempt.Outcome == InstallOutcome.NoDevice)
        {
            return attempt;
        }

        var disabled = devices.Where(d => d.ProblemCode == ProblemCodes.Disabled).ToList();
        if (attempt.Outcome == InstallOutcome.Installed)
        {
            attempt = ApplyLostExtensions(attempt, before);
        }

        // WHY looked at after a failure too: a call may fail after it already enabled the device. WHY all devices: an
        // extension INF goes onto every device with its ID, not only onto this one.
        if (disabled.Count == 0)
        {
            return attempt;
        }

        // WHY these when the devices can't be read: the calls can have enabled only them, and disabling a disabled device
        // changes nothing.
        bool scanned = Scan(out var now) is null;
        foreach (var device in disabled.Where(d => scanned
            ? now.Any(n => n.ProblemCode != ProblemCodes.Disabled && string.Equals(n.InstanceId, d.InstanceId, StringComparison.OrdinalIgnoreCase))
            : ReferenceEquals(d, before) || before.AppliedExtensions.Any(e => Matching([d], e.MatchedId).Count > 0)))
        {
            var again = DeviceActions.Disable(device.InstanceId);
            attempt = attempt with { RebootRequired = attempt.RebootRequired || again.RebootRequired };
            if (!again.Succeeded)
            {
                attempt = WithError(attempt, $"{(ReferenceEquals(device, before) ? "the device" : device.DisplayName)} was disabled before and is enabled now: {again.Error}");
            }
        }

        return attempt;
    }

    /// <summary>
    /// Applies the extension INFs the device had before and does not have now. One that can't be applied doesn't change
    /// the outcome: the old driver is back, and the error says what is missing.
    /// </summary>
    private static InstallAttempt ApplyLostExtensions(InstallAttempt attempt, Device before)
    {
        if (before.ExtensionConfigurations.Count == 0)
        {
            return attempt;
        }

        if (Scan(out var now) is { } failure)
        {
            return WithError(attempt, $"the driver's add-ons could not be checked: {failure.Error}");
        }

        foreach (var (inf, matchedId) in before.AppliedExtensions)
        {
            // WHY looked at for each one: Windows may apply the others from the driver store together with the first.
            if (now.Any(d => Is(d, before) && Has(d, inf)))
            {
                continue;
            }

            if (StorageControllersWithout(inf, matchedId, before, now) is [var storage, ..])
            {
                attempt = WithError(attempt, $"the driver's add-on {inf} was not put back: it would also change the storage controller {storage.DisplayName}");
                continue;
            }

            InstallAttempt extension;
            try
            {
                extension = UpdateAll(matchedId, DriverBackup.DriverStoreInf(inf));
            }
            catch (Win32Exception ex)
            {
                extension = new InstallAttempt(InstallOutcome.Failed, false, ex.Message);
            }

            attempt = attempt with { RebootRequired = attempt.RebootRequired || extension.RebootRequired };
            if (Scan(out var after) is { } unread)
            {
                return WithError(attempt, $"the driver's add-ons could not be checked: {unread.Error}");
            }

            // WHY the device decides, not the answer: success only means that some device got it. After a restart request
            // the record may come later.
            if (!after.Any(d => Is(d, before) && Has(d, inf)) && !(extension.Outcome == InstallOutcome.Installed && attempt.RebootRequired))
            {
                attempt = WithError(attempt, $"the driver's add-on {inf} was not put back: {extension.Error ?? "Windows refused it"}");
            }

            var others = after.Where(d => !Is(d, before) && Has(d, inf) && !now.Any(n => Is(n, d) && Has(n, inf))).Select(d => d.DisplayName).ToList();
            if (others.Count > 0)
            {
                attempt = WithError(attempt, $"Windows also added the driver's add-on {inf} to {string.Join(", ", others)}");
            }

            now = after;
        }

        return attempt;
    }

    /// <summary>
    /// Storage controllers other than <paramref name="device"/> that would get the extension INF with it. WHY: they are
    /// only changed when the user picks them by hand. One that already has this very INF stays as it is.
    /// </summary>
    internal static IReadOnlyList<Device> StorageControllersWithout(string inf, string matchedId, Device device, IEnumerable<Device> present) =>
        [.. Matching(present, matchedId).Where(d =>
            !Is(d, device)
            && d.Driver is not null
            && d.ClassGuid is { } cls && DriverRanker.BootCriticalClasses.Contains(cls)
            && !Has(d, inf))];

    private static bool Is(Device device, Device other) => string.Equals(device.InstanceId, other.InstanceId, StringComparison.OrdinalIgnoreCase);

    private static bool Has(Device device, string inf) => device.ExtensionInfs.Contains(inf, StringComparer.OrdinalIgnoreCase);

    private static InstallAttempt WithError(InstallAttempt attempt, string error) =>
        attempt with { Error = attempt.Error is null ? error : $"{attempt.Error}; {error}" };

    /// <summary>
    /// Whether the INF, or with null the whole driver store, has a driver for the device that Windows ranks better than
    /// the installed one. Returns why that could not be read, or null.
    /// </summary>
    private static InstallAttempt? IsBetter(string instanceId, string? infPath, out bool better)
    {
        bool found = false;
        var attempt = OnDevice(instanceId, (set, device) =>
        {
            var none = new InstallAttempt(InstallOutcome.NotBetter, false, null);
            if (ListDrivers(set, device, DriverList.Available, infPath, out var offered) is { } noOffered)
            {
                return noOffered;
            }

            if (offered.Count == 0)
            {
                return none;
            }

            if (ListDrivers(set, device, DriverList.Installed, null, out var installed) is { } noInstalled)
            {
                return noInstalled;
            }

            found = installed.Count == 0 || offered.Min(d => d.Order).CompareTo(installed.Min(d => d.Order)) < 0;
            return none;
        });
        better = found;

        // A device that went away meanwhile can't be updated either.
        return attempt.Outcome == InstallOutcome.Failed ? attempt : null;
    }

    /// <summary>A driver from a driver list Windows built for a device, with the rank Windows gave it.</summary>
    private readonly record struct ListedDriver(SP_DRVINFO_DATA_V2_W Info, uint Rank)
    {
        /// <summary>
        /// Smallest = the one Windows prefers: lowest rank, then newest date, then highest version ("Overview of the
        /// Driver Package Selection Process" on Microsoft Learn).
        /// </summary>
        public (uint Rank, ulong Date, ulong Version) Order =>
            RankOrder(Rank, ((ulong)(uint)Info.DriverDate.dwHighDateTime << 32) | (uint)Info.DriverDate.dwLowDateTime, Info.DriverVersion);
    }

    internal static (uint Rank, ulong Date, ulong Version) RankOrder(uint rank, ulong date, ulong version) =>
        (rank, ulong.MaxValue - date, ulong.MaxValue - version);

    private delegate InstallAttempt DeviceStep(HDEVINFO set, SP_DEVINFO_DATA* device);

    /// <summary>Opens the device for <paramref name="step"/>, with Windows' own dialogs off.</summary>
    private static InstallAttempt OnDevice(string instanceId, DeviceStep step)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        RequireX64();

        using var set = PInvoke.SetupDiCreateDeviceInfoList((Guid?)null, HWND.Null);
        if (set.IsInvalid)
        {
            return Fail("SetupDiCreateDeviceInfoList");
        }

        var device = new SP_DEVINFO_DATA { cbSize = (uint)sizeof(SP_DEVINFO_DATA) };
        if (!PInvoke.SetupDiOpenDeviceInfo(set, instanceId, HWND.Null, 0, ref device))
        {
            return (WIN32_ERROR)Marshal.GetLastPInvokeError() == WIN32_ERROR.ERROR_NO_SUCH_DEVINST
                ? new InstallAttempt(InstallOutcome.NoDevice, false, null)
                : Fail("SetupDiOpenDeviceInfo");
        }

        // WHY: same as INSTALLFLAG_NONINTERACTIVE, which DiInstallDevice doesn't have.
        var before = PInvoke.SetupSetNonInteractiveMode(true);
        try
        {
            return step((HDEVINFO)set.DangerousGetHandle(), &device);
        }
        finally
        {
            PInvoke.SetupSetNonInteractiveMode(before);
        }
    }

    private enum DriverList
    {
        /// <summary>The drivers that fit, from one INF or from the driver store.</summary>
        Available,

        /// <summary>The installed driver; empty when the device has none.</summary>
        Installed,
    }

    /// <summary>
    /// The drivers for the device: from <paramref name="infPath"/> only (DI_ENUMSINGLEINF), from the whole driver store
    /// when it is null, or the installed one (DI_FLAGSEX_INSTALLEDDRIVER). Returns why it failed, or null.
    /// The list stays with the device, as DiInstallDevice needs it, until the next call or the end of the step.
    /// </summary>
    private static InstallAttempt? ListDrivers(HDEVINFO set, SP_DEVINFO_DATA* device, DriverList list, string? infPath, out List<ListedDriver> drivers)
    {
        drivers = [];
        PInvoke.SetupDiDestroyDriverInfoList(set, device, SETUP_DI_DRIVER_TYPE.SPDIT_COMPATDRIVER);

        var parameters = new SP_DEVINSTALL_PARAMS_W { cbSize = (uint)Marshal.SizeOf<SP_DEVINSTALL_PARAMS_W>() };
        if (!PInvoke.SetupDiGetDeviceInstallParams(set, device, ref parameters))
        {
            return Fail("SetupDiGetDeviceInstallParams");
        }

        string fullInf = infPath is null ? "" : Path.GetFullPath(infPath);
        if (fullInf.Length >= parameters.DriverPath.Length)
        {
            return new InstallAttempt(InstallOutcome.Failed, false, $"INF path too long: {fullInf}");
        }

        var path = parameters.DriverPath.AsSpan();
        path.Clear();
        fullInf.AsSpan().CopyTo(path);

        // WHY: drivers for PnP devices are usually "exclude from select"; the docs say this flag is needed to list them.
        parameters.FlagsEx |= SETUP_DI_DEVICE_INSTALL_FLAGS_EX.DI_FLAGSEX_ALLOWEXCLUDEDDRVS;
        parameters.Flags = infPath is null
            ? parameters.Flags & ~SETUP_DI_DEVICE_INSTALL_FLAGS.DI_ENUMSINGLEINF
            : parameters.Flags | SETUP_DI_DEVICE_INSTALL_FLAGS.DI_ENUMSINGLEINF;
        parameters.FlagsEx = list == DriverList.Installed
            ? parameters.FlagsEx | SETUP_DI_DEVICE_INSTALL_FLAGS_EX.DI_FLAGSEX_INSTALLEDDRIVER
            : parameters.FlagsEx & ~SETUP_DI_DEVICE_INSTALL_FLAGS_EX.DI_FLAGSEX_INSTALLEDDRIVER;

        if (!PInvoke.SetupDiSetDeviceInstallParams(set, device, parameters))
        {
            return Fail("SetupDiSetDeviceInstallParams");
        }

        if (!PInvoke.SetupDiBuildDriverInfoList(set, device, SETUP_DI_DRIVER_TYPE.SPDIT_COMPATDRIVER))
        {
            return Fail("SetupDiBuildDriverInfoList");
        }

        for (uint i = 0; ; i++)
        {
            var driver = new SP_DRVINFO_DATA_V2_W { cbSize = (uint)sizeof(SP_DRVINFO_DATA_V2_W) };
            if (!PInvoke.SetupDiEnumDriverInfo(set, device, SETUP_DI_DRIVER_TYPE.SPDIT_COMPATDRIVER, i, &driver))
            {
                return (WIN32_ERROR)Marshal.GetLastPInvokeError() == WIN32_ERROR.ERROR_NO_MORE_ITEMS ? null : Fail("SetupDiEnumDriverInfo");
            }

            var install = new SP_DRVINSTALL_PARAMS { cbSize = (uint)sizeof(SP_DRVINSTALL_PARAMS) };
            if (!PInvoke.SetupDiGetDriverInstallParams(set, device, &driver, &install))
            {
                return Fail("SetupDiGetDriverInstallParams");
            }

            drivers.Add(new ListedDriver(driver, install.Rank));
        }
    }

    private static InstallAttempt Install(HDEVINFO set, SP_DEVINFO_DATA* device, SP_DRVINFO_DATA_V2_W driver)
    {
        BOOL reboot = false;
        return PInvoke.DiInstallDevice(HWND.Null, set, device, &driver, 0, &reboot)
            ? new InstallAttempt(InstallOutcome.Installed, reboot, null)
            : Fail("DiInstallDevice");
    }

    /// <summary>Windows packs a driver version as four 16-bit parts in one 64-bit value (major in the high word).</summary>
    internal static ulong Pack(DriverVersion v) =>
        ((ulong)v.Major << 48) | ((ulong)v.Minor << 32) | ((ulong)v.Build << 16) | v.Revision;

    private static InstallAttempt Fail(string call)
    {
        int error = Marshal.GetLastPInvokeError();
        return new InstallAttempt(InstallOutcome.Failed, false, $"{call} failed: {Text(error)}");
    }

    /// <summary>
    /// What Windows says about an error of its driver setup, with the number. WHY changed first: those errors (0xE0000xxx) have no
    /// text of their own, only the result code made of them has one (<c>HRESULT_FROM_SETUPAPI</c> in setupapi.h).
    /// </summary>
    internal static string Text(int error)
    {
        const uint SetupApi = 0xE0000000;
        int withText = ((uint)error & SetupApi) == SetupApi ? unchecked((int)(0x800F0000 | ((uint)error & 0xFFFF))) : error;
        return $"{new Win32Exception(withText).Message} (0x{(uint)error:X8})";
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
