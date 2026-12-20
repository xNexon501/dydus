using Dydus.Core.Gpu;
using Dydus.Core.History;

namespace Dydus.Engine;

/// <summary>One run in the history: an update of several drivers, a graphics driver, a rollback.</summary>
/// <param name="Id">The first entry's ID, the same each time the history is read.</param>
/// <param name="Time">When the run's first driver was done.</param>
/// <param name="Shown">What to show at once: what failed, then what has a problem, then what was installed.</param>
/// <param name="Folded">The rest: what does not fit, and drivers Windows or DYDUŚ left as they were.</param>
/// <param name="Planned">All drivers of the run, the cancelled ones too.</param>
/// <param name="Installed">How many of them went in.</param>
/// <param name="Stopped">The run ended before it got to every driver.</param>
public sealed record HistoryRun(
    string Id,
    DateTimeOffset Time,
    IReadOnlyList<HistoryEntry> Shown,
    IReadOnlyList<HistoryEntry> Folded,
    int Planned,
    int Installed,
    bool Stopped)
{
    /// <summary>The run put a previous driver back.</summary>
    public bool IsRollback => Shown.Concat(Folded).All(HistoryRuns.IsRollback);
}

/// <summary>
/// Sorts the history into runs, for showing it. WHY: a run of nine drivers was nine rows with the same time, and a stopped
/// run put its cancelled drivers above the only real change.
/// </summary>
public static class HistoryRuns
{
    /// <summary>How many drivers of a run are shown at once.</summary>
    public const int ShownEntries = 3;

    /// <summary>
    /// Entries of older versions don't name their run: the next one belongs to it when it came within this time. WHY so
    /// long: the entry is written when the driver is in, and a large one takes minutes.
    /// </summary>
    private static readonly TimeSpan _sameRun = TimeSpan.FromMinutes(10);

    /// <summary>The runs, newest first. A run in which nothing was even tried (all cancelled) is left out: its log has it.</summary>
    public static IReadOnlyList<HistoryRun> From(InstallHistory history)
    {
        ArgumentNullException.ThrowIfNull(history);
        var runs = new List<List<HistoryEntry>>();
        foreach (var entry in history.Entries)
        {
            if (runs.Count > 0 && IsSameRun(runs[^1], entry))
            {
                runs[^1].Add(entry);
            }
            else
            {
                runs.Add([entry]);
            }
        }

        return [.. runs.Select(Run).Where(r => r.Shown.Count + r.Folded.Count > 0).Reverse()];
    }

    private static bool IsSameRun(List<HistoryEntry> run, HistoryEntry entry)
    {
        var (first, before) = (run[0], run[^1]);
        if (before.Run is not null || entry.Run is not null)
        {
            return before.Run == entry.Run;
        }

        // WHY the source for a graphics card: its update is a run of its own, and the card's HDMI audio driver in it comes
        // from the same package.
        return !IsRollback(before) && !IsRollback(entry)
            && (entry.Time - before.Time).Duration() <= _sameRun
            && ((CardVendor(first) is null && CardVendor(entry) is null) || first.Source == entry.Source);
    }

    /// <summary>
    /// The maker of the graphics card an entry is about; null for other devices. WHY from the matched PCI ID and the
    /// package: an entry has no device class, and NVIDIA's and AMD's drivers for their PCI devices are only installed for
    /// the card itself. Intel makes many other PCI devices, so its cards are known only by Windows' basic display driver
    /// (display.inf) they had before.
    /// </summary>
    public static GpuVendor? CardVendor(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return PciDeviceId.FromHardwareIds([entry.MatchedId])?.Vendor switch
        {
            GpuVendor.Nvidia => GpuVendor.Nvidia,
            GpuVendor.Amd when !entry.Source.StartsWith("Microsoft Update Catalog", StringComparison.Ordinal) && !entry.Source.StartsWith("AMD chipset", StringComparison.Ordinal) => GpuVendor.Amd,
            GpuVendor.Intel when HadBasicDriver(entry) => GpuVendor.Intel,
            _ => null,
        };
    }

    /// <summary>The device ran on the display driver that ships with Windows.</summary>
    public static bool HadBasicDriver(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return string.Equals(entry.Old.InfName, "display.inf", StringComparison.OrdinalIgnoreCase);
    }

    private static HistoryRun Run(List<HistoryEntry> entries)
    {
        var tried = entries.Where(e => InstallReasons.Of(e) is not (InstallReason.Cancelled or InstallReason.NoRestorePoint)).ToList();

        // WHY OrderBy: it keeps the order of the run among equals.
        var results = tried.Where(e => e.Result != InstallResult.KeptCurrent).OrderBy(Rank).ToList();
        var kept = tried.Where(e => e.Result == InstallResult.KeptCurrent);

        // WHY one more than the limit still fits: "and 1 more" would take the same room as the driver itself.
        // WHY everything with a graphics card's options: there are few, and each has its own "Undo".
        int shown = results.Count <= ShownEntries + 1 || results.Any(e => e.Option is not null) ? results.Count : ShownEntries;
        return new HistoryRun(
            entries[0].Id,
            entries[0].Time,
            results[..shown],
            [.. results[shown..], .. kept],
            entries.Count(e => e.Option is null),
            entries.Count(e => e.Option is null && e.Result is InstallResult.Installed or InstallResult.RebootRequired),
            tried.Count < entries.Count);
    }

    // WHY the options of a graphics card last, also one that failed: they belong to the driver above them.
    private static int Rank(HistoryEntry entry) =>
        entry.Option is not null ? 3
        : entry.Result == InstallResult.Failed ? 0
        : InstallReasons.Of(entry) == InstallReason.DeviceProblem ? 1
        : 2;

    /// <summary>The entry was written by a rollback, also by one that failed.</summary>
    public static bool IsRollback(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Source.StartsWith(Rollback.SourcePrefix, StringComparison.Ordinal);
    }
}
