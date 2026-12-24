using System.ComponentModel;
using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Engine;
using Dydus.Sources.Download;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>One package of an update run: what it is, and in a column of its own what happens to it.</summary>
public sealed partial class UpdateItem : INotifyPropertyChanged
{
    private bool _finished;
    private RunMark _mark = RunMark.None;

    public event PropertyChangedEventHandler? PropertyChanged;

    public required string Name { get; init; }

    public required string Glyph { get; init; }

    public KindLine Line { get; init; } = KindLine.Empty;

    public string Old { get; init; } = "";

    public string New { get; init; } = "";

    public bool HasVersions => New.Length > 0;

    /// <summary>Both versions in one line, for a narrow window.</summary>
    public string Versions => Old.Length > 0 ? $"{Old} -> {New}" : New;

    /// <summary>One or two words: waiting, downloading, installed.</summary>
    public string State { get; private set; } = Strings.Get("State_Waiting");

    /// <summary>Under the state: how much, how long, or what it waits for.</summary>
    public string Detail { get; private set; } = "";

    /// <summary>The whole reason, where the detail has only room for a few words. Null for none.</summary>
    public string? Tip { get; private set; }

    /// <summary>Why it did not go in, or what is wrong now; under the name, because it is a sentence.</summary>
    public string Note { get; private set; } = "";

    /// <summary>Something happens to this very item now.</summary>
    public bool IsBusy { get; private set; }

    /// <summary>A bar only for what is measured: the download.</summary>
    public Visibility BarVisibility { get; private set; } = Visibility.Collapsed;

    public double Percent { get; private set; }

    /// <summary>How it ended; empty until then.</summary>
    public Style Icon => _mark.Icon();

    internal static UpdateItem From(DeviceUpdateCheck check)
    {
        var offer = check.Best!.Candidate;
        var kind = PackageNames.KindOf(check.Device, offer);
        var (name, own) = DeviceText.NameOf(check.Device, offer);
        return new UpdateItem
        {
            Name = name,
            Glyph = KindIcons.Of(kind),
            Line = own is null ? KindLine.Of(kind, offer.Provider) : KindLine.Of(own),
            Old = check.AddonNames is null ? check.Device.Driver?.Version ?? Strings.Get("Row_None") : "",
            New = check.AddonNames is { } addons ? Strings.Format("Versions_Addon", addons) : offer.Version.ToString(),
        };
    }

    /// <summary>The row of a graphics card.</summary>
    internal static UpdateItem From(GpuCheck check)
    {
        var (old, @new) = GpuRow.VersionPair(check);
        return new UpdateItem
        {
            Name = GpuRow.NameInList(check.Gpu),
            Glyph = KindIcons.Of(DeviceKind.Graphics),
            Line = KindLine.Of(DeviceKind.Graphics, GpuRow.VendorName(check.Gpu.Vendor)),
            Old = old,
            New = @new,
        };
    }

    /// <summary>A row for something the plan did not have: a part of a graphics card's package, or an option of it.</summary>
    internal static UpdateItem From(HistoryEntry entry)
    {
        if (entry.Option is not null)
        {
            return ForOption(OptionText.Name(entry));
        }

        var kind = DeviceText.KindOf(entry);
        return new UpdateItem
        {
            Name = entry.DeviceName,
            Glyph = KindIcons.Of(kind),
            Line = KindLine.Of(kind, entry.New.Provider),
            Old = entry.Old.Version ?? Strings.Get("Row_None"),
            New = entry.New.Version ?? "?",
        };
    }

    internal static UpdateItem ForOption(string name) => new() { Name = name, Glyph = KindIcons.Of(DeviceKind.Graphics) };

    /// <summary>Nothing happens to the item now.</summary>
    /// <param name="why">What it waits for, a text <c>Detail_&lt;why&gt;</c>.</param>
    internal void Wait(string why, params object[] args) => Say(Strings.Get("State_Waiting"), Strings.Format("Detail_" + why, args), busy: false);

    /// <summary>It waits for a reason that takes a sentence, shown when the mouse rests on it.</summary>
    internal void WaitBecause(string why, string sentence)
    {
        Wait(why);
        Tip = sentence;
        OnPropertyChanged(nameof(Tip));
    }

    /// <summary>It does not go in; its result comes at the end of the run.</summary>
    internal void Skip() => Say(Strings.Get("State_Skipped"), "", busy: false);

    internal void NotChanged() => Say(Strings.Get("Option_NotChanged"), "", busy: false);

    internal void Applied() => Say(Strings.Get("Option_Applied"), "", busy: false);

    /// <param name="state">A text <c>State_&lt;state&gt;</c>.</param>
    /// <param name="detail">A text <c>Detail_&lt;detail&gt;</c>; empty for none.</param>
    internal void Busy(string state, string detail = "") => Say(Strings.Get("State_" + state), detail.Length > 0 ? Strings.Get("Detail_" + detail) : "", busy: true);

    /// <param name="card">A graphics card: its maker's setup takes minutes and says nothing meanwhile.</param>
    internal void Installing(TimeSpan time, bool card) =>
        Say(Strings.Get("State_Installing"), card ? Strings.Format("Detail_CardTime", RunText.Time(time)) : RunText.Time(time), busy: true);

    internal void Downloading(DownloadProgress p)
    {
        double? percent = p.TotalBytes is > 0 and var total ? 100.0 * p.Bytes / total : null;
        string detail = p.TotalBytes is > 0 and var of ? Strings.Format("Detail_DownloadOf", Megabytes(p.Bytes), Megabytes(of)) : Strings.Format("Detail_Download", Megabytes(p.Bytes));
        Say(Strings.Get("State_Downloading"), detail, busy: true, percent);
    }

    /// <summary>It is copied from a folder, usually on a slow stick.</summary>
    internal void Copying(long bytes, long total) =>
        Say(Strings.Get("State_Copying"), Strings.Format("Detail_DownloadOf", Megabytes(bytes), Megabytes(total)), busy: true, total > 0 ? 100.0 * bytes / total : null);

    internal void Done(HistoryEntry entry)
    {
        var (state, detail, note) = ResultOf(entry);
        Say(state, detail, busy: false);
        _finished = true;
        _mark = RunMarks.Of(entry);
        Note = note;
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(Icon));
    }

    /// <summary>The run broke off: whatever happened to the item is over.</summary>
    internal void Stop() => Say(State, Detail, busy: false);

    /// <summary>
    /// WHY nothing after the result: progress events arrive through the UI queue, so a late "downloading" from a cancelled
    /// download can come after it.
    /// </summary>
    private void Say(string state, string detail, bool busy, double? percent = null)
    {
        if (_finished)
        {
            return;
        }

        (State, Detail, IsBusy, Tip) = (state, detail, busy, null);
        (Percent, BarVisibility) = (percent ?? 0, percent is null ? Visibility.Collapsed : Visibility.Visible);
        foreach (string name in (string[])[nameof(State), nameof(Detail), nameof(IsBusy), nameof(Tip), nameof(Percent), nameof(BarVisibility)])
        {
            OnPropertyChanged(name);
        }
    }

    /// <summary>The result for the column of the states, and the sentence for under the name.</summary>
    private static (string State, string Detail, string Note) ResultOf(HistoryEntry entry)
    {
        string restart = entry.Result == InstallResult.RebootRequired || entry.Message == Updater.RestartReason ? Strings.Get("Detail_Restart") : "";
        if (entry.Option is not null)
        {
            return entry.Result == InstallResult.Failed
                ? (Strings.Get("State_Failed"), "", OptionText.Result(entry, restartDue: false))
                : (Strings.Get("Option_Applied"), restart, "");
        }

        string installed = Strings.Get("Result_Installed");
        string not = Strings.Get("Result_Failed");
        string reason = DeviceText.Reason(entry) ?? "";
        return (InstallReasons.Of(entry), entry.Result) switch
        {
            (InstallReason.Cancelled, _) => (Strings.Get("State_Cancelled"), "", ""),
            (InstallReason.NoRestorePoint, _) => (not, Strings.Get("Detail_NoRestorePoint"), ""),
            (_, InstallResult.Installed or InstallResult.RebootRequired) => (installed, restart, reason),
            (_, InstallResult.KeptCurrent) => (not, Strings.Get(entry.Addon is null ? "Detail_Kept" : "Detail_AddonKept"), reason),
            _ => (not, "", reason),
        };
    }

    /// <summary>The result in a few words, with the reason when there is one.</summary>
    internal static string StatusOf(HistoryEntry entry)
    {
        if (entry.Option is not null)
        {
            bool restart = entry.Result == InstallResult.RebootRequired || entry.Message == Updater.RestartReason;
            return OptionText.Result(entry, restart) is { Length: > 0 } text ? text : Strings.Get("Option_Applied");
        }

        var reason = InstallReasons.Of(entry);

        // WHY alone: these texts already say that it was or was not installed.
        if (reason is InstallReason.Cancelled or InstallReason.NoRestorePoint or InstallReason.DeviceProblem)
        {
            return DeviceText.Reason(entry)!;
        }

        string result = entry.Result switch
        {
            InstallResult.Installed => Strings.Get("Result_Installed"),
            InstallResult.RebootRequired => Strings.Get("Result_RebootRequired"),
            InstallResult.KeptCurrent when entry.Addon is not null => Strings.Get("Result_AddonKept"),
            InstallResult.KeptCurrent => Strings.Get("Result_KeptCurrent"),
            _ => Strings.Get("Result_Failed"),
        };

        return DeviceText.Reason(entry) is { } why ? $"{result}. {why}" : result;
    }

    private static string Megabytes(long bytes) => (bytes / (1024.0 * 1024)).ToString(bytes < 10L << 20 ? "0.0" : "0", CultureInfo.CurrentCulture);

    private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
