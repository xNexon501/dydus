using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// Deletes the copies of replaced drivers and removed driver parts that nothing in the history can put back any more. WHY: only
/// the newest change of a device can be rolled back, so every update made the copy before it useless, and a graphics driver's is
/// 1 to 2 GB.
/// </summary>
public static class OldBackups
{
    /// <summary>
    /// Needs an elevated process and the <see cref="RunLock"/> held by the caller. WHY the lock: a run copies a driver before its
    /// entry is in the history. A copy that can't be deleted stays until the next time.
    /// </summary>
    /// <returns>How many copies were deleted.</returns>
    public static int Delete(InstallHistory history)
    {
        int deleted = 0;
        foreach (string folder in Unused(history).Where(DriverBackup.Exists))
        {
            try
            {
                DriverBackup.Delete(folder);
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It only takes space.
            }
        }

        return deleted;
    }

    /// <summary>
    /// The backup folders that only entries name which can't use them any more. WHY only folders an entry names: about any other
    /// one nothing is known, and when the history file was lost, all copies would look unneeded. WHY folders and not entries:
    /// cards that shared a driver share its copy.
    /// </summary>
    internal static IReadOnlyList<string> Unused(InstallHistory history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var named = history.Entries.Where(e => e.BackupFolder is not null).ToList();
        var needed = named.Where(e => MayNeed(history, e)).Select(e => e.BackupFolder!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. named.Select(e => e.BackupFolder!).Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !needed.Contains(f))];
    }

    private static bool MayNeed(InstallHistory history, HistoryEntry entry) => entry switch
    {
        // An option this version does not know was written by a newer DYDUŚ, which may still undo it.
        { Option: not null } => GpuOptionRun.OptionOf(entry) is null || GpuOptionRun.CanUndo(history, entry),

        // WHY kept although it can't be rolled back: Windows may have changed the driver before the install failed or was cut
        // off, and then the copy is the way back by hand. WHY only the last one: each new attempt copies the same driver again.
        { Result: InstallResult.Failed } => Rollback.NewerChange(history, entry) is null
            && history.Entries.Last(e => e.IsDriver && e.BackupFolder is not null && string.Equals(e.DeviceInstanceId, entry.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)) == entry,
        _ => Rollback.CanRollBack(history, entry),
    };
}
