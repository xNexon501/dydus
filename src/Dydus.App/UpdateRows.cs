using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Dydus.Core.Drivers;
using Dydus.Core.History;
using Dydus.Engine;
using Dydus.Sources.Download;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>One package of an update run: its status and download progress.</summary>
public sealed partial class UpdateItem : INotifyPropertyChanged
{
    private string _status = "";
    private bool _busy;
    private bool _indeterminate = true;
    private double _percent;
    private bool _finished;
    private RunMark _mark = RunMark.None;

    public event PropertyChangedEventHandler? PropertyChanged;

    public required string Name { get; init; }

    public required string Versions { get; init; }

    public string Status
    {
        get => _status;
        set
        {
            // WHY: progress events arrive through the UI queue, so a late "downloading" from a cancelled download
            // can come after the item's result; the result stays.
            if (!_finished)
            {
                Set(ref _status, value);
            }
        }
    }

    /// <summary>Shows the bar while something happens to this item.</summary>
    public bool IsBusy
    {
        get => _busy;
        set
        {
            if (Set(ref _busy, value))
            {
                OnPropertyChanged(nameof(BarOpacity));
            }
        }
    }

    /// <summary>WHY by opacity: the bar keeps its room, so the rows below don't move when it comes and goes.</summary>
    public double BarOpacity => _busy ? 1 : 0;

    /// <summary>How it ended; empty until then.</summary>
    public Style Icon => _mark.Icon();

    public bool IsIndeterminate
    {
        get => _indeterminate;
        set => Set(ref _indeterminate, value);
    }

    public double Percent
    {
        get => _percent;
        set => Set(ref _percent, value);
    }

    internal static UpdateItem From(DeviceUpdateCheck check) => new()
    {
        Name = DeviceText.NameOf(check.Device, check.Best!.Candidate).Name,
        Versions = check.AddonNames is { } addons
            ? Strings.Format("Versions_Addon", addons)
            : $"{check.Device.Driver?.Version ?? Strings.Get("Row_None")} -> {check.Best!.Candidate.Version}",
        Status = Strings.Get("Item_Queued"),
    };

    internal void Busy(string status)
    {
        if (_finished)
        {
            return;
        }

        Status = status;
        IsIndeterminate = true;
        IsBusy = true;
    }

    internal void Downloading(DownloadProgress p)
    {
        if (_finished)
        {
            return;
        }

        IsBusy = true;
        if (p.TotalBytes is > 0 and var total)
        {
            IsIndeterminate = false;
            Percent = 100.0 * p.Bytes / total;
            Status = Strings.Format("Item_DownloadingOf", Megabytes(p.Bytes), Megabytes(total));
        }
        else
        {
            IsIndeterminate = true;
            Status = Strings.Format("Item_DownloadingBytes", Megabytes(p.Bytes));
        }
    }

    internal void Done(HistoryEntry entry)
    {
        IsBusy = false;
        Status = StatusOf(entry);
        _finished = true;
        _mark = RunMarks.Of(entry);
        OnPropertyChanged(nameof(Icon));
    }

    /// <summary>The result in a few words, with the reason when there is one.</summary>
    internal static string StatusOf(HistoryEntry entry)
    {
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

        // WHY no reason after a success: what is left then is a technical remark (a certificate, an add-on) for the log.
        return entry.Result is InstallResult.Installed or InstallResult.RebootRequired && reason == InstallReason.Other ? $"{result}. {Strings.Get("Reason_Remark")}"
            : DeviceText.Reason(entry) is { } why ? $"{result}. {why}"
            : result;
    }

    private static string Megabytes(long bytes) => (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.CurrentCulture);

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
