using Dydus.Core.Drivers;

namespace Dydus.Core.Hardware;

/// <summary>What the user can do about a device that reports a problem code.</summary>
public enum DeviceFix
{
    /// <summary>Turn a disabled device (code 22) back on.</summary>
    Enable,

    /// <summary>Stop and start the device again, keeping its driver.</summary>
    RestartDevice,

    /// <summary>Uninstall the device and let Windows find it again and install the best driver it has.</summary>
    ReinstallDriver,

    /// <summary>Only a Windows restart helps (code 14, and the codes whose Learn page says to restart).</summary>
    RestartWindows,
}

/// <summary>
/// Which fixes are offered for a device with a problem code. Pure logic: the actions themselves are in the Windows
/// project. Source for the codes: Microsoft Learn, "Device Manager error messages" and the per-code pages.
/// </summary>
public static class DeviceFixes
{
    /// <summary>
    /// Codes whose Learn page says to restart Windows (or that resolve on their own), so restarting or reinstalling
    /// the device does not help: 14 restart required, 21 being removed ("transitory ... restart your computer"),
    /// 47 prepared for safe removal ("unplug the device ... or restart"), 54 being reset ("the system should be
    /// rebooted" when it stays).
    /// </summary>
    private static readonly HashSet<uint> _restartWindowsOnly = [ProblemCodes.RestartRequired, 21, 47, 54];

    /// <summary>
    /// Codes nothing here can fix, per their Learn pages: 29 disabled in the firmware, 46 Windows is shutting down,
    /// 51 waiting on another device ("no resolution"), 53 reserved by the kernel debugger, 55 blocked by a DMA
    /// policy until sign-in, 56 class configuration not finished ("frequently transient"), 57 not assignable to a
    /// guest. WHY no device action for them: a restart or an uninstall could break what the code protects (e.g. the
    /// debugger's network link).
    /// </summary>
    private static readonly HashSet<uint> _noFix = [ProblemCodes.DisabledInFirmware, 46, 51, 53, 55, 56, 57];

    /// <summary>
    /// The disk drive class. Not boot-critical for updates (the disk driver is inbox), but a device with a disk below
    /// it is never uninstalled: see <see cref="CanReinstall"/>.
    /// </summary>
    private static readonly Guid _diskDriveClass = new("4d36e967-e325-11ce-bfc1-08002be10318");

    /// <summary>
    /// Enumerators that no bus re-enumeration brings back: root-enumerated devices (<c>ROOT\</c>), devices made by
    /// the software device API (<c>SWD\</c>, recreated only by the software that made them) and the device tree root
    /// (<c>HTREE\</c>).
    /// </summary>
    private static readonly string[] _softwareEnumerators = [@"ROOT\", @"SWD\", @"HTREE\"];

    /// <summary>
    /// A device made by a program and not by hardware (a virtual network adapter, a helper like PawnIO): it exists
    /// only once that program is installed.
    /// </summary>
    public static bool IsSoftwareDevice(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return _softwareEnumerators.Any(e => device.InstanceId.StartsWith(e, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Every device that reports a problem code, hidden ones too, by name.</summary>
    public static IReadOnlyList<Device> Problems(IEnumerable<Device> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return [.. devices.Where(d => d.ProblemCode is not null).OrderBy(d => d.DisplayName, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>
    /// The fixes offered for <paramref name="device"/>, in the order they are shown. <paramref name="present"/> is
    /// every present device (from the same scan), used to see what sits below it. Empty for a device without a
    /// problem code and for the codes nothing here can fix (<see cref="HasNoFix"/>).
    /// </summary>
    public static IReadOnlyList<DeviceFix> For(Device device, IReadOnlyCollection<Device> present)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(present);
        return device.ProblemCode switch
        {
            null => [],
            ProblemCodes.Disabled => [DeviceFix.Enable],
            { } code when _restartWindowsOnly.Contains(code) => [DeviceFix.RestartWindows],
            { } code when _noFix.Contains(code) => [],
            _ when !CanReinstall(device, present) => [DeviceFix.RestartDevice],
            _ => [DeviceFix.RestartDevice, DeviceFix.ReinstallDriver],
        };
    }

    /// <summary>The device reports a code that no action here can fix (it is temporary, or set on purpose).</summary>
    public static bool HasNoFix(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.ProblemCode is { } code && _noFix.Contains(code);
    }

    /// <summary>
    /// Whether the device may be uninstalled and found again. Not for software-enumerated devices (see
    /// <see cref="_softwareEnumerators"/>): once uninstalled they would not come back. Not when the device itself or
    /// any device below it is a storage controller (the boot-critical classes that are never updated automatically
    /// either) or a disk: uninstalling a device removes the devices below it too, and losing the system disk can
    /// leave Windows unable to boot. So a USB controller or a PCIe port with a disk behind it is restart-only.
    /// </summary>
    public static bool CanReinstall(Device device, IReadOnlyCollection<Device> present)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(present);
        if (IsSoftwareDevice(device))
        {
            return false;
        }

        var children = present
            .Where(d => d.ParentInstanceId is not null)
            .ToLookup(d => d.ParentInstanceId!, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<Device>([device]);
        while (pending.TryPop(out var current))
        {
            if (!seen.Add(current.InstanceId))
            {
                continue;
            }

            if (current.ClassGuid is { } cls && (DriverRanker.BootCriticalClasses.Contains(cls) || cls == _diskDriveClass))
            {
                return false;
            }

            foreach (var child in children[current.InstanceId])
            {
                pending.Push(child);
            }
        }

        return true;
    }

    /// <summary>The device's problem is fixed by a (new) driver, so the Drivers tab may have one for it.</summary>
    public static bool SuggestDriverCheck(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return ProblemCodes.IsDriverProblem(device.ProblemCode);
    }
}
