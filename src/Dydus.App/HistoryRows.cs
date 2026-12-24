using System.ComponentModel;
using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Windows.Trust;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>One run in the History tab: when it was, how it ended, and its drivers once it is unfolded.</summary>
public sealed partial class HistoryRunPanel : INotifyPropertyChanged
{
    private readonly Dictionary<string, bool> _opened;
    private readonly string _id;
    private readonly Func<IReadOnlyList<HistoryRow>> _makeRows;
    private IReadOnlyList<HistoryRow>? _rows;
    private bool _isOpen;

    private HistoryRunPanel(HistoryRun run, bool isNewest, Dictionary<string, bool> opened, Func<HistoryEntry, HistoryRow> makeRow)
    {
        var entries = run.Entries;
        int failed = entries.Count(e => RunMarks.Of(e) == RunMark.Failed);
        _id = run.Id;
        _opened = opened;
        _makeRows = () => [.. entries.Select(makeRow)];
        When = WhenOf(run.Time.ToLocalTime());
        Text = TextOf(run, entries);
        Errors = failed > 0 ? Strings.Count("History_Errors", failed) : "";
        _isOpen = opened.TryGetValue(_id, out bool open) ? open : isNewest;
        if (_isOpen)
        {
            // WHY kept: a "Restore" in this run makes a newer one, and this one must not fold under the user's hands.
            opened[_id] = true;
        }

        _rows = _isOpen ? _makeRows() : null;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string When { get; }

    public string Text { get; }

    /// <summary>"1 error": in the heading, so that a folded run does not hide it. Empty for none.</summary>
    public string Errors { get; }

    /// <summary>The heading for a screen reader.</summary>
    public string Name => string.Join(", ", new[] { When, Text, Errors }.Where(t => t.Length > 0));

    public bool IsOpen
    {
        get => _isOpen;
        set
        {
            if (_isOpen == value)
            {
                return;
            }

            _isOpen = value;
            _opened[_id] = value;
            if (value && _rows is null)
            {
                _rows = _makeRows();
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Rows)));
            }
        }
    }

    /// <summary>
    /// The run's drivers, none until it is unfolded for the first time. WHY: a history of a year has hundreds of them, each with
    /// a look for its backup, and mostly only the newest run is read.
    /// </summary>
    public IReadOnlyList<HistoryRow> Rows => _rows ?? [];

    /// <summary>The whole list, newest run first.</summary>
    /// <param name="opened">What is unfolded, by the run's ID; the newest run when it says nothing. The runs keep it up to date.</param>
    internal static List<HistoryRunPanel> From(InstallHistory history, Dictionary<string, bool> opened)
    {
        // WHY only when a row asks: the list of the logs is read from the disk.
        var logs = new Lazy<IReadOnlyList<LogFile>>(AppLogs.OwnLogs);
        return [.. HistoryRuns.From(history).Select((run, i) => new HistoryRunPanel(run, isNewest: i == 0, opened, Row))];

        HistoryRow Row(HistoryEntry e) => HistoryRow.From(
            e,
            Rollback.CanRollBack(history, e) || GpuOptionRun.CanUndo(history, e),
            RunMarks.Of(e) == RunMark.Failed ? LogFiles.OfRun(logs.Value, e.Time)?.Path : null);
    }

    private static string TextOf(HistoryRun run, IReadOnlyList<HistoryEntry> entries) => run switch
    {
        { IsRollback: true } => Strings.Get(entries.All(e => e.Option is not null) ? "History_RunUndo" : "History_RunRollback"),
        _ when entries.All(e => e.Option is not null) => Strings.Get("History_RunOptions"),
        _ when entries.Any(e => HistoryRuns.CardVendor(e) is not null) => Strings.Get("History_RunCard"),
        { Installed: 0, Stopped: true } => Strings.Get("History_RunNothingStopped"),
        { Installed: 0 } => Strings.Get("History_RunNothing"),
        _ when run.Installed == run.Planned => Strings.Count("History_RunAll", run.Planned),
        _ => Strings.Count("History_RunInstalled", run.Planned, run.Installed) + (run.Stopped ? Strings.Get("History_RunStopped") : ""),
    };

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

/// <summary>One entry in the History tab.</summary>
public sealed partial class HistoryRow
{
    private HistoryRow(HistoryEntry entry)
    {
        Entry = entry;
    }

    public required string Name { get; init; }

    /// <summary>What the device is and who made the driver; for an option of a graphics card the card.</summary>
    public required KindLine Line { get; init; }

    /// <summary>What there is to say besides "installed".</summary>
    public required string Text { get; init; }

    /// <summary>The driver before and after, only when it changed.</summary>
    public required string Old { get; init; }

    public required string New { get; init; }

    public bool HasVersions => New.Length > 0;

    /// <summary>Both versions in one line, for a narrow window.</summary>
    public string Versions => $"{Old} -> {New}";

    public required DriverDetails Details { get; init; }

    public bool CanRestore { get; init; }

    public string RestoreText => Strings.Get(Entry.Option is null ? "History_Restore" : "History_Undo");

    public string RestoreTip => Strings.Get(Entry.Option is null ? "History_RestoreTip" : "History_UndoTip");

    public Visibility RestoreVisibility => CanRestore ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The log of a driver that was not installed, while it is kept.</summary>
    public string? LogPath { get; init; }

    public Visibility LogVisibility => LogPath is null ? Visibility.Collapsed : Visibility.Visible;

    public Style Icon => RunMarks.Of(Entry).Icon();

    internal HistoryEntry Entry { get; }

    /// <summary>Room for the button. WHY also in a row without one: the versions would not stand under each other.</summary>
    public static double ButtonRoom(bool isNarrow) => isNarrow ? 0 : 106;

    internal static HistoryRow From(HistoryEntry e, bool canRestore, string? logPath)
    {
        string name = NameOf(e);
        bool changed = e is { Option: null, Addon: null, Result: not (InstallResult.Failed or InstallResult.KeptCurrent) };
        return new HistoryRow(e)
        {
            Name = name,
            Line = LineOf(e, name),
            Text = TextOf(e),
            Old = changed ? VersionOf(e, e.Old) ?? Strings.Get("Row_None") : "",
            New = changed ? VersionOf(e, e.New) ?? "?" : "",
            Details = DetailsOf(e),
            CanRestore = canRestore,
            LogPath = logPath,
        };
    }

    private static KindLine LineOf(HistoryEntry e, string name) =>
        e.Option is not null ? KindLine.Of(Strings.Format("Versions_Option", e.DeviceName))
        : e is { Addon: { } addon, Result: not (InstallResult.Failed or InstallResult.KeptCurrent) } ? KindLine.Of(Strings.Format("Versions_Addon", addon))

        // WHY the device's own name: the row is called after the kind and the maker already ("Network adapter (Intel)").
        : HistoryRuns.CardVendor(e) is null && name != e.DeviceName ? KindLine.Of(e.DeviceName)
        : KindLine.Of(DeviceText.KindOf(e), e.New.Provider ?? (HistoryRuns.CardVendor(e) is { } vendor ? GpuRow.VendorName(vendor) : null));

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

    private static DriverDetails DetailsOf(HistoryEntry e)
    {
        // WHY other titles for a driver that did not go in: "is" would claim that the device has it.
        bool wentIn = e.Result is not (InstallResult.Failed or InstallResult.KeptCurrent);
        return new DriverDetails(
            Strings.Get(wentIn ? "Details_Was" : "Details_Now"),
            Strings.Get(wentIn ? "Details_Is" : "Details_New"),
            e.Option is { } option ? [.. option.Values.Select(v => new DetailRow(v.Name, Number(v.Old), Number(v.New)))] : DriverRows(e, wentIn),
            Facts(e),
            Note: "",
            CopyOf(e));
    }

    private static List<DetailRow> DriverRows(HistoryEntry e, bool wentIn)
    {
        string backup = e.BackupFolder is { } folder ? Strings.Get(EngineCalls.Current.HasBackup(folder) ? "Details_BackupSaved" : "Details_BackupDeleted")
            : e.Result is InstallResult.Installed or InstallResult.RebootRequired && e.Old.InfName is not null && e.IsDriver ? Strings.Get("Details_NoBackup")
            : "";

        // WHY only for a driver that went in: nobody asks who signed one that was refused, and the log has the reason.
        string signer = e.Signer is null || !wentIn ? ""
            : e.Signer == ExpectedSigner.MicrosoftWhql.CommonName ? Strings.Get("Details_SignedWhql")
            : Strings.Format("Details_SignedBy", e.Signer);
        List<DetailRow> rows =
        [
            new(Strings.Get("Details_Version"), VersionOf(e, e.Old) ?? Strings.Get("Row_None"), VersionOf(e, e.New) ?? "?"),
            new(Strings.Get("Details_Date"), DeviceText.RowDate(e.Old.Date), DeviceText.RowDate(e.New.Date)),
            new(Strings.Get("Details_Maker"), e.Old.Provider ?? "", e.New.Provider ?? ""),
            new(Strings.Get("Details_Signature"), "", signer),
            new(Strings.Get("Details_Backup"), backup, ""),
        ];
        return [.. rows.Where(r => r.Old.Length + r.New.Length > 0)];
    }

    private static List<DetailFact> Facts(HistoryEntry e)
    {
        // WHY also Windows' versions: the row has the ones of the card's maker, and Device Manager shows Windows'.
        bool same = VersionOf(e, e.Old) == e.Old.Version && VersionOf(e, e.New) == e.New.Version;
        (string Key, string? Value)[] facts =
        [
            ("Details_Device", e.DeviceInstanceId),
            ("Details_MatchedId", e.MatchedId),
            ("Details_WindowsVersion", same || e.Option is not null ? null : Change(e.Old.Version, e.New.Version)),
            ("Details_Inf", Change(e.Old.InfName, e.New.InfName)),
            ("Details_Option", e.Option?.Option),
            ("Details_Source", e.Source),
            ("Details_BackupFolder", e.BackupFolder is { } folder && EngineCalls.Current.HasBackup(folder) ? folder : null),
            ("Details_RestorePoint", e.RestorePoint?.ToString(CultureInfo.InvariantCulture)),
            ("Details_Entry", e.Id),
            ("Details_Message", e.Message),
        ];
        return [.. facts.Where(f => !string.IsNullOrEmpty(f.Value)).Select(f => new DetailFact(Strings.Get(f.Key), f.Value!))];
    }

    private static string Change(string? old, string? @new) => string.Join(" -> ", new[] { old, @new }.Where(v => !string.IsNullOrEmpty(v)).Distinct());

    private static string Number(uint? value) => value?.ToString(CultureInfo.InvariantCulture) ?? Strings.Get("Details_None");

    /// <summary>The entry as plain text, for "Copy all".</summary>
    private static string CopyOf(HistoryEntry e) => string.Join('\n',
        $"{Strings.Get("Details_Device")}: {e.DeviceInstanceId}",
        $"{Strings.Get("Details_MatchedId")}: {e.MatchedId}",
        Changes(e),
        $"{Strings.Get("Details_Source")}: {e.Source}",
        $"{Strings.Get("Details_Backup")}: {(e.BackupFolder is not { } folder ? Strings.Get(e.Old.InfName is null ? "Details_None" : "Details_NoBackup") : EngineCalls.Current.HasBackup(folder) ? folder : Strings.Get("Details_BackupDeleted"))}",
        $"{Strings.Get("Details_RestorePoint")}: {e.RestorePoint?.ToString(CultureInfo.InvariantCulture) ?? Strings.Get("Details_None")}",
        $"{Strings.Get("Details_Entry")}: {e.Id}")
        + (e.Signer is { } signer ? $"\n{Strings.Get("Details_Signature")}: {signer}" : "")
        + (e.Message is { Length: > 0 } message ? $"\n{Strings.Get("Details_Message")}: {message}" : "");

    private static string Changes(HistoryEntry e)
    {
        if (e.Option is not { } option)
        {
            return $"{Strings.Get("Details_OldDriver")}: {Driver(e.Old)}\n{Strings.Get("Details_NewDriver")}: {Driver(e.New)}";
        }

        return string.Join('\n', option.Values.Select(v => $"{v.Name}: {Number(v.Old)} -> {Number(v.New)}").Prepend($"{Strings.Get("Details_Option")}: {option.Option}"));
    }

    private static string Driver(HistoryDriver d) => d.Version is null && d.InfName is null && d.Release is null
        ? Strings.Get("Row_NoDriver")
        : string.Join(", ", new[] { d.Version, d.Release, d.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), d.Provider, d.InfName }.Where(s => s is not null));
}
