using Dydus.Core;
using Dydus.Core.Hardware;
using Dydus.Windows;

namespace Dydus.Engine;

public enum DeviceFixResult
{
    /// <summary>The device works now (no problem code).</summary>
    Works,

    /// <summary>The action ran, but the device still reports a problem code.</summary>
    StillProblem,

    /// <summary>Windows has to restart to finish the action.</summary>
    RestartWindows,

    /// <summary>The device was uninstalled and did not come back.</summary>
    NotBack,

    /// <summary>The action is not offered for this device, or the device is gone. Nothing was changed.</summary>
    NotAllowed,

    /// <summary>The action failed; see the message.</summary>
    Failed,
}

/// <summary>
/// What one fix did. <see cref="Device"/> is the device as read after the action (null when not present).
/// <see cref="DriverBefore"/> is set when the device came back with a different driver than it had before a
/// reinstall (Windows picks the driver, which can be another one than the user had, e.g. a generic one).
/// </summary>
public sealed record DeviceFixOutcome(DeviceFixResult Result, Device? Device, string? Message)
{
    public InstalledDriver? DriverBefore { get; init; }
}

/// <summary>
/// Runs one <see cref="DeviceFix"/> on a device with a problem. The caller holds the <see cref="RunLock"/>, like
/// for an update or a rollback: a device must not be uninstalled while a driver is being installed on it.
/// </summary>
public static class DeviceFixer
{
    /// <summary>
    /// Reads the device again, checks the fix is still offered for it (the list may be minutes old), runs it and
    /// reads the device once more. <see cref="DeviceFix.RestartWindows"/> is not run here: the caller restarts
    /// Windows after asking the user.
    /// </summary>
    public static DeviceFixOutcome Run(string instanceId, DeviceFix fix)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);

        // WHY the whole tree and not only this device: whether it may be reinstalled depends on the devices below it.
        var present = DeviceScanner.Scan();
        if (present.FirstOrDefault(d => string.Equals(d.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase)) is not { } before)
        {
            return new DeviceFixOutcome(DeviceFixResult.NotAllowed, null, "the device is not there any more.");
        }

        if (fix == DeviceFix.RestartWindows || !DeviceFixes.For(before, present).Contains(fix))
        {
            return new DeviceFixOutcome(DeviceFixResult.NotAllowed, before, $"'{fix}' is not offered for this device ({before.StatusText}).");
        }

        var action = fix switch
        {
            DeviceFix.Enable => DeviceActions.Enable(instanceId),
            DeviceFix.RestartDevice => DeviceActions.Restart(instanceId),
            _ => DeviceActions.Reinstall(instanceId),
        };
        var after = WhileConfiguring(() => DeviceScanner.Find(instanceId), Thread.Sleep);
        var outcome = Interpret(action, after, after is not null && DeviceRestart.Needed(after));
        return DriverChanged(before.Driver, after?.Driver) ? outcome with { DriverBefore = before.Driver } : outcome;
    }

    /// <summary>
    /// Reads the device again while it reports code 56 (Windows still setting up its class configuration), up to
    /// <paramref name="tries"/> reads half a second apart. WHY: seen live on a Bluetooth network device, which read as
    /// code 56 right after a reinstall and was working 3 s later; reporting "still a problem" then would be wrong.
    /// </summary>
    internal static Device? WhileConfiguring(Func<Device?> read, Action<TimeSpan> wait, int tries = 30)
    {
        var device = read();
        for (int i = 1; i < tries && device?.ProblemCode == ProblemCodes.NeedClassConfig; i++)
        {
            wait(TimeSpan.FromMilliseconds(500));
            device = read();
        }

        return device;
    }

    /// <summary>
    /// The device came back with another driver package, version or provider than before. A device that is not back
    /// (or has no driver yet) is not a change: there is nothing to compare.
    /// </summary>
    internal static bool DriverChanged(InstalledDriver? before, InstalledDriver? after) =>
        before is not null && after is not null
        && (!string.Equals(before.InfPath, after.InfPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(before.Version, after.Version, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(before.Provider, after.Provider, StringComparison.OrdinalIgnoreCase));

    /// <summary>e.g. "Realtek 6.0.9764.1 (oem12.inf)", for the CLI and the GUI.</summary>
    public static string Describe(InstalledDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        string text = string.Join(" ", new[] { driver.Provider, driver.Version }.Where(s => !string.IsNullOrWhiteSpace(s)));
        string inf = WindowsPath.FileName(driver.InfPath ?? "");
        return inf.Length == 0 ? text : $"{text} ({inf})".TrimStart();
    }

    /// <summary>
    /// Turns an action's result and the device as read afterwards into an outcome. A failed action still returns
    /// the device as it is now, so the list can show its current state.
    /// </summary>
    internal static DeviceFixOutcome Interpret(DeviceActionResult action, Device? after, bool deviceNeedsRestart)
    {
        if (!action.Succeeded)
        {
            return new DeviceFixOutcome(DeviceFixResult.Failed, after, action.Error);
        }

        if (action.RebootRequired || deviceNeedsRestart)
        {
            return new DeviceFixOutcome(DeviceFixResult.RestartWindows, after, null);
        }

        return after switch
        {
            null => new DeviceFixOutcome(DeviceFixResult.NotBack, null, null),
            { ProblemCode: null } => new DeviceFixOutcome(DeviceFixResult.Works, after, null),
            _ => new DeviceFixOutcome(DeviceFixResult.StillProblem, after, after.StatusText),
        };
    }
}
