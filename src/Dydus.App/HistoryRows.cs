using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>Anything in the History tab's list.</summary>
public abstract class HistoryItem;

/// <summary>Picks the layout by the item's type.</summary>
public sealed partial class HistoryTemplates : DataTemplateSelector
{
    public DataTemplate? Heading { get; set; }

    public DataTemplate? Row { get; set; }

    public DataTemplate? More { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item switch
    {
        HistoryHeading => Heading,
        HistoryMore => More,
        _ => Row,
    };

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

/// <summary>The heading of one run: when it was and how it ended.</summary>
public sealed class HistoryHeading : HistoryItem
{
    internal HistoryHeading(HistoryRun run)
    {
        When = WhenOf(run.Time.ToLocalTime());
        Text = run switch
        {
            { IsRollback: true } => Strings.Get(run.Shown.Concat(run.Folded).All(e => e.Option is not null) ? "History_RunUndo" : "History_RunRollback"),
            _ when run.Shown.Concat(run.Folded).All(e => e.Option is not null) => Strings.Get("History_RunOptions"),
            _ when run.Shown.Concat(run.Folded).Any(e => HistoryRuns.CardVendor(e) is not null) => Strings.Get("History_RunCard"),
            { Installed: 0, Stopped: true } => Strings.Get("History_RunNothingStopped"),
            { Installed: 0 } => Strings.Get("History_RunNothing"),
            _ when run.Installed == run.Planned => Strings.Count("History_RunAll", run.Planned),
            _ => Strings.Count("History_RunInstalled", run.Planned, run.Installed) + (run.Stopped ? Strings.Get("History_RunStopped") : ""),
        };
    }

    public string When { get; }

    public string Text { get; }

    /// <summary>"Today, 18:12", "3 December, 20:40", and with the year when it is another one.</summary>
    private static string WhenOf(DateTimeOffset time)
    {
        var today = DateTime.Today;
        string day = (today - time.Date).Days switch
        {
            0 => Strings.Get("History_Today"),
            1 => Strings.Get("History_Yesterday"),

            // WHY not the long date format for another year: it has the weekday too.
            _ => time.ToString("M", Strings.Culture) + (time.Year == today.Year ? "" : time.ToString(" yyyy", Strings.Culture)),
        };
        return $"{day}, {time.ToString("t", CultureInfo.CurrentCulture)}";
    }
}

/// <summary>"and 5 more drivers": a click puts the rest of the run in its place.</summary>
public sealed class HistoryMore : HistoryItem
{
    internal HistoryMore(string runId, IReadOnlyList<HistoryRow> rows, bool allKept)
    {
        RunId = runId;
        Rows = rows;
        Text = Strings.Count(allKept ? "History_Kept" : "History_More", rows.Count);
    }

    internal string RunId { get; }

    internal IReadOnlyList<HistoryRow> Rows { get; }

    public string Text { get; }
}

/// <summary>One entry in the History tab.</summary>
public sealed partial class HistoryRow : HistoryItem
{
    public required string Name { get; init; }

    /// <summary>"24.40.0.3 -> 24.80.0.2", only when the driver changed.</summary>
    public required string Versions { get; init; }

    /// <summary>What there is to say besides "installed".</summary>
    public required string Text { get; init; }

    public required string Details { get; init; }

    public bool CanRestore { get; init; }

    public string RestoreText => Strings.Get(Entry.Option is null ? "History_Restore" : "History_Undo");

    public Visibility RestoreVisibility => CanRestore ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The log of a driver that was not installed, while it is kept.</summary>
    public string? LogPath { get; init; }

    public Visibility LogVisibility => LogPath is null ? Visibility.Collapsed : Visibility.Visible;

    public Style Icon => RunMarks.Of(Entry).Icon();

    private HistoryRow(HistoryEntry entry)
    {
        Entry = entry;
    }

    internal HistoryEntry Entry { get; }

    /// <summary>The whole list, newest run first.</summary>
    /// <param name="opened">Runs whose "and 5 more drivers" was clicked.</param>
    internal static List<HistoryItem> From(InstallHistory history, IReadOnlyCollection<string> opened)
    {
        var items = new List<HistoryItem>();
        var runs = HistoryRuns.From(history);
        var logs = runs.Any(r => r.Shown.Concat(r.Folded).Any(e => RunMarks.Of(e) == RunMark.Failed)) ? AppLogs.OwnLogs() : [];
        foreach (var run in runs)
        {
            items.Add(new HistoryHeading(run));
            items.AddRange(run.Shown.Select(Row));
            var folded = run.Folded.Select(Row).ToList();
            if (folded.Count == 0 || opened.Contains(run.Id))
            {
                items.AddRange(folded);
            }
            else
            {
                items.Add(new HistoryMore(run.Id, folded, run.Folded.All(e => e.Result == InstallResult.KeptCurrent)));
            }
        }

        return items;

        HistoryRow Row(HistoryEntry e) => From(e, Rollback.CanRollBack(history, e) || GpuOptionRun.CanUndo(history, e), RunMarks.Of(e) == RunMark.Failed ? LogFiles.OfRun(logs, e.Time)?.Path : null);
    }

    private static HistoryRow From(HistoryEntry e, bool canRestore, string? logPath) => new(e)
    {
        Name = NameOf(e),
        Versions = e.Option is not null ? Strings.Format("Versions_Option", e.DeviceName)
            : e.Result is InstallResult.Failed or InstallResult.KeptCurrent ? ""
            : e.Addon is { } addon ? Strings.Format("Versions_Addon", addon)
            : VersionsOf(e),
        Text = TextOf(e),
        Details = DetailsOf(e),
        CanRestore = canRestore,
        LogPath = logPath,
    };

    private static string TextOf(HistoryEntry e)
    {
        if (e.Option is not null)
        {
            return OptionText.Result(e, PendingRestart.IsDue(e, RunningWindows.Now));
        }

        // WHY the engine's message as is for a rollback: there are no plain words for those; for an install it is in the details.
        if (HistoryRuns.IsRollback(e))
        {
            return e.Result == InstallResult.RolledBack ? (e.Message == Updater.RestartReason ? RestartText(e) : e.Message ?? "")
                : e.Message is { Length: > 0 } message ? $"{Strings.Get("Result_RollbackFailed")}: {message}"
                : Strings.Get("Result_RollbackFailed");
        }

        // WHY nothing for a driver that is in: the icon and the versions say it.
        return e.Result switch
        {
            InstallResult.Installed => DeviceText.Reason(e) ?? "",
            InstallResult.RebootRequired => string.Join(' ', new[] { RestartText(e), DeviceText.Reason(e) ?? "" }.Where(t => t.Length > 0)),
            _ => UpdateItem.StatusOf(e),
        };
    }

    /// <summary>WHY only until Windows was restarted: the entry stays in the history for good, the restart doesn't stay due.</summary>
    private static string RestartText(HistoryEntry e) =>
        PendingRestart.IsDue(e, RunningWindows.Now) ? Strings.Get("Summary_RestartToFinish") : "";

    /// <summary>WHY not always the device's own name: without a driver it has only its bus's, or that of Windows' basic driver.</summary>
    internal static string NameOf(HistoryEntry e) =>
        e.Option is not null ? OptionText.Name(e)
        : HistoryRuns.CardVendor(e) is { } vendor && (e.Old.Version is null || HistoryRuns.HadBasicDriver(e)) ? Strings.Format("Card_Nameless", GpuRow.VendorName(vendor))
        : e.Old.Version is null && Enum.TryParse<DeviceKind>(e.Kind, out var kind) && Enum.IsDefined(kind) && kind != DeviceKind.Other ? DeviceText.KindName(kind, PackageNames.ShortMaker(e.New.Provider))
        : e.DeviceName;

    private static string VersionsOf(HistoryEntry e) => $"{VersionOf(e, e.Old) ?? Strings.Get("Row_None")} -> {VersionOf(e, e.New) ?? "?"}";

    /// <summary>The version as the card's maker writes it, as on the Graphics card tab; the details have Windows' version.</summary>
    internal static string? VersionOf(HistoryEntry e, HistoryDriver driver) =>
        HasReleases(e) && driver.Release is { } release ? release
        : driver.Version is { } version && HistoryRuns.CardVendor(e) == GpuVendor.Nvidia ? GpuRow.VersionOf(version, driver.Provider)
        : driver.Version ?? driver.Release;

    /// <summary>
    /// Both drivers have their maker's version (or there was none before), and they differ. WHY: Windows' number next to
    /// AMD's reads like a downgrade, and two builds of one AMD version would look the same.
    /// </summary>
    private static bool HasReleases(HistoryEntry e)
    {
        bool Known(HistoryDriver d) => d.Release is not null || d.Version is null || string.Equals(d.InfName, "display.inf", StringComparison.OrdinalIgnoreCase);
        return Known(e.Old) && Known(e.New) && e.Old.Release != e.New.Release;
    }

    private static string DetailsOf(HistoryEntry e) => string.Join('\n',
        $"{Strings.Get("Details_Device")}: {e.DeviceInstanceId}",
        $"{Strings.Get("Details_MatchedId")}: {e.MatchedId}",
        Changes(e),
        $"{Strings.Get("Details_Source")}: {e.Source}",
        $"{Strings.Get("Details_Backup")}: {(e.BackupFolder is not { } folder ? Strings.Get(e.Old.InfName is null ? "Details_None" : "Details_NoBackup") : EngineCalls.Current.HasBackup(folder) ? folder : Strings.Get("Details_BackupDeleted"))}",
        $"{Strings.Get("Details_RestorePoint")}: {e.RestorePoint?.ToString(CultureInfo.InvariantCulture) ?? Strings.Get("Details_None")}",
        $"{Strings.Get("Details_Entry")}: {e.Id}") + (e.Message is { Length: > 0 } message ? $"\n{Strings.Get("Details_Message")}: {message}" : "");

    private static string Changes(HistoryEntry e)
    {
        if (e.Option is not { } option)
        {
            return $"{Strings.Get("Details_OldDriver")}: {Driver(e.Old)}\n{Strings.Get("Details_NewDriver")}: {Driver(e.New)}";
        }

        string Number(uint? value) => value?.ToString(CultureInfo.InvariantCulture) ?? Strings.Get("Details_None");
        return string.Join('\n', option.Values.Select(v => $"{v.Name}: {Number(v.Old)} -> {Number(v.New)}").Prepend($"{Strings.Get("Details_Option")}: {option.Option}"));
    }

    private static string Driver(HistoryDriver d) => d.Version is null && d.InfName is null && d.Release is null
        ? Strings.Get("Row_NoDriver")
        : string.Join(", ", new[] { d.Version, d.Release, d.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), d.Provider, d.InfName }.Where(s => s is not null));
}
