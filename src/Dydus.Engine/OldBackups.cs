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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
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
        var named = history.Entries.Where(e => !string.IsNullOrWhiteSpace(e.BackupFolder)).ToList();
        var needed = named.Where((e, i) => MayNeed(history, e, named.Skip(i + 1))).Select(e => e.BackupFolder!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. named.Select(e => e.BackupFolder!).Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !needed.Contains(f))];
    }

    /// <param name="later">The entries after it that name a copy.</param>
    private static bool MayNeed(InstallHistory history, HistoryEntry entry, IEnumerable<HistoryEntry> later) => entry switch
    {
        // An option this version does not know was written by a newer DYDUŚ, which may still undo it.
        { Option: not null } => GpuOptionRun.OptionOf(entry) is null || GpuOptionRun.CanUndo(history, entry),

        // WHY kept although it can't be rolled back: Windows may have changed the driver before the install failed or was cut
        // off, and then the copy is the way back by hand. WHY not when a later failed attempt copied the same driver: that one is enough.
        { Result: InstallResult.Failed } => Rollback.NewerChange(history, entry) is null
            && !later.Any(e => e is { IsDriver: true, Result: InstallResult.Failed }
                && string.Equals(e.DeviceInstanceId, entry.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)
                && e.Old.Version == entry.Old.Version
                && string.Equals(e.Old.InfName, entry.Old.InfName, StringComparison.OrdinalIgnoreCase)),
        _ => Rollback.CanRollBack(history, entry),
    };
}
