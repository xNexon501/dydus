using Dydus.Core.Hardware;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>What the install of a graphics card's driver asks of Windows. WHY a record: tests put their own in.</summary>
/// <param name="Backup">See <see cref="DriverBackup.Backup"/>.</param>
/// <param name="DeleteBackup">Deletes a backup this run made and nothing needs.</param>
/// <param name="Update">Installs an INF on every device with an ID; the devices are those of the last scan.</param>
/// <param name="WaitForInstalls">Waits until Windows has finished the installs it is doing.</param>
/// <param name="AmdVersion">See <see cref="GpuChecker.AmdVersionOf"/>.</param>
internal sealed record CardCalls(
    Func<IReadOnlyList<Device>> Scan,
    Func<Device, string, string?> Backup,
    Action<string> DeleteBackup,
    Func<string, string, IReadOnlyList<Device>, InstallAttempt> Update,
    Action WaitForInstalls,
    Func<Device, string?> AmdVersion)
{
    public static readonly CardCalls Windows = new(DeviceScanner.Scan, DriverBackup.Backup, DriverBackup.Delete, DriverInstaller.Update, DeviceActions.WaitForInstalls, GpuChecker.AmdVersionOf);

    /// <summary>
    /// The devices after an install of <paramref name="installed"/>. WHY a second look when one is missing: a device can be away
    /// for a moment after its driver was replaced.
    /// </summary>
    public IReadOnlyList<Device> ScanAfter(IReadOnlyList<Device> installed)
    {
        var now = Scan();
        if (installed.All(i => now.Any(d => string.Equals(d.InstanceId, i.InstanceId, StringComparison.OrdinalIgnoreCase))))
        {
            return now;
        }

        WaitForInstalls();
        return Scan();
    }

    /// <summary>
    /// Backs up the drivers of all <paramref name="devices"/>, one copy for those with the same package. WHY one copy: a graphics
    /// driver's package has 1 to 2 GB, and several cards of one maker nearly always run the same one.
    /// </summary>
    /// <param name="ids">The history entry of each device.</param>
    /// <returns>The backup folder of each device; null for a driver that ships with Windows.</returns>
    /// <remarks>When one fails, the ones made before it are deleted: nothing gets installed then.</remarks>
    public IReadOnlyList<string?> BackUp(IReadOnlyList<Device> devices, IReadOnlyList<string> ids)
    {
        var folders = new List<string?>();
        var byInf = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var (device, id) in devices.Zip(ids))
            {
                string inf = device.Driver?.InfPath ?? "";
                if (!byInf.TryGetValue(inf, out string? folder))
                {
                    folder = Backup(device, id);
                    byInf[inf] = folder;
                }

                folders.Add(folder);
            }

            return folders;
        }
        catch
        {
            DeleteUnused(folders, []);
            throw;
        }
    }

    /// <summary>Deletes those of <paramref name="folders"/> that are not among <paramref name="used"/>.</summary>
    public void DeleteUnused(IEnumerable<string?> folders, IReadOnlyCollection<string?> used)
    {
        foreach (string folder in folders.OfType<string>().Distinct().Where(f => !used.Contains(f)))
        {
            try
            {
                DeleteBackup(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It only takes space.
            }
        }
    }
}
