using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;

namespace Dydus.Engine;

/// <summary>
/// Notices that a device no longer has the driver DYDUŚ installed, but an older one again. WHY not who did it: Windows Update
/// does this, a Windows upgrade and the user too, and nothing on the PC says it for sure.
/// </summary>
public static class DriverBack
{
    /// <returns>The entry of the newer driver, or null when the device still has it, or it was rolled back in DYDUŚ.</returns>
    public static HistoryEntry? Find(InstallHistory? history, Device device, RunningWindows windows)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(windows);
        if (history is null || device.DriverUnread || DriverVersion.ParseOrNull(device.Driver?.Version) is not { } now)
        {
            return null;
        }

        var last = history.Entries.LastOrDefault(e => e.IsDriver
            && string.Equals(e.DeviceInstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase)
            && e.Result is InstallResult.Installed or InstallResult.RebootRequired or InstallResult.RolledBack);

        // WHY nothing before a due restart: until then Windows still names the old driver.
        if (last is null or { Result: InstallResult.RolledBack }
            || PendingRestart.IsDue(last, windows)
            || DriverVersion.ParseOrNull(last.New.Version) is not { } installed
            || now == installed)
        {
            return null;
        }

        // WHY also the one it had before, whatever its number: a maker's 6.0 takes the place of Windows' general 10.0.
        return now < installed || now == DriverVersion.ParseOrNull(last.Old.Version) ? last : null;
    }
}
