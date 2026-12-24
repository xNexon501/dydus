using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Dydus.Core.Backup;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Offline;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Dydus.App;

/// <summary>
/// A driver on the Tools tab that can go into a folder, with a checkbox and, once saved, what happened to it.
/// </summary>
public abstract partial class FolderRow : INotifyPropertyChanged
{
    private string _status = "";
    private bool _problem;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Bound two-way to the row's checkbox.</summary>
    public bool? Selected { get; set; }

    /// <summary>False once the package is in the folder or while a download runs.</summary>
    public bool CanSelect { get; set; } = true;

    public bool IsNetwork { get; protected init; }

    public Visibility NetworkVisibility => IsNetwork ? Visibility.Visible : Visibility.Collapsed;

    public string Name { get; protected init; } = "";

    public string Versions { get; protected init; } = "";

    public string Details { get; protected init; } = "";

    public string Size { get; protected init; } = "";

    public string Status
    {
        get => _status;
        private set
        {
            if (_status != value)
            {
                _status = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(StatusVisibility));
            }
        }
    }

    public Visibility StatusVisibility => _status.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Brush StatusBrush => (Brush)Application.Current.Resources[_problem ? "SystemFillColorCautionBrush" : "TextFillColorSecondaryBrush"];

    /// <param name="problem">Shown in the caution color (the package was not saved).</param>
    public void SetStatus(string status, bool problem = false)
    {
        _problem = problem;
        Status = status;
        OnPropertyChanged(nameof(StatusBrush));
    }

    /// <summary>Back to what the row said before anything was done with it.</summary>
    public virtual void ClearStatus() => SetStatus("");

    protected static string Join(params string?[] parts) => string.Join("  |  ", parts.Where(s => !string.IsNullOrWhiteSpace(s)));

    protected static string SizeText(long? bytes) =>
        bytes is { } known ? StoreCleanup.FormatSize(known, CultureInfo.CurrentCulture) : Strings.Get("Cleanup_SizeUnknown");

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One driver found for a device of a saved list (step 2 of "PC without internet").</summary>
public sealed partial class OfflineRow : FolderRow
{
    /// <param name="owner">For a software component: the device it belongs to, when known.</param>
    public OfflineRow(DeviceUpdateCheck check, Device? owner)
    {
        ArgumentNullException.ThrowIfNull(check);
        Check = check;
        Device = check.Device;
        var candidate = check.Best!.Candidate;
        Bytes = candidate.SizeBytes;
        IsNetwork = NetworkAdapters.IsNetworkAdapter(check.Device);

        // WHY storage controllers unticked: the same default as on the Drivers tab (a storage driver that doesn't
        // work can stop Windows from booting); the user can still tick them.
        Selected = !check.ManualOnly;

        // WHY the owner: a PC has several components that all are just called "Software components".
        Name = owner is null ? check.Device.DisplayName : Strings.Format("Row_ComponentOf", check.Device.DisplayName, owner.DisplayName);
        Versions = Strings.Format("Confirm_Item", check.Device.Driver?.Version ?? Strings.Get("Row_NoDriver"), candidate.Version, candidate.Source);
        Details = Join(candidate.Title, candidate.Date.ToString("d", CultureInfo.CurrentCulture)) + (check.ReplacesGeneric ? "\n" + Strings.Get("Row_MakersDriver") : "");
        Size = SizeText(candidate.SizeBytes);
        ClearStatus();
    }

    /// <param name="card">A graphics card with a driver to install.</param>
    public OfflineRow(GpuCheck card)
    {
        ArgumentNullException.ThrowIfNull(card);
        Card = card;
        Device = card.Gpu.Device;
        var offer = card.Offer!;
        Bytes = offer.SizeBytes;
        Selected = true;
        Name = GpuRow.CardName(card.Gpu);
        var (old, @new) = GpuRow.VersionPair(card);

        // WHY not the installer's host: AMD's is "www2.ati.com", which says nothing to most people.
        Versions = Strings.Format("Confirm_Item", old, @new, offer.Package is null ? GpuRow.VendorName(offer.Vendor) : offer.DownloadFrom);
        Details = Join(offer.Title, offer.Date.ToString("d", CultureInfo.CurrentCulture));
        Size = SizeText(offer.SizeBytes);
    }

    public override void ClearStatus() => SetStatus(Check?.ManualOnly == true ? Strings.Get("Row_ManualOnly") : "");

    /// <summary>The device's driver; null for a graphics card.</summary>
    public DeviceUpdateCheck? Check { get; }

    /// <summary>The graphics card with its maker's driver; null for every other device.</summary>
    public GpuCheck? Card { get; }

    public Device Device { get; }

    /// <summary>The size of the download, when its source says it.</summary>
    public long? Bytes { get; }

    /// <summary>Whether the folder has this very driver for the device already.</summary>
    public bool IsIn(OfflineManifest manifest) => Card is not null ? OfflineDrivers.HasCard(manifest, Card) : OfflineDrivers.HasPackage(manifest, Check!.Best!.Candidate);

    /// <summary>The package is in the folder already: shown so, and not downloaded again.</summary>
    public void MarkInFolder()
    {
        Selected = false;
        CanSelect = false;
        SetStatus(Strings.Get("Offline_RowAlreadyInFolder"));
    }
}

/// <summary>One driver of this PC that can go into a driver backup, with its add-ons.</summary>
public sealed partial class BackupRow : FolderRow
{
    public BackupRow(BackupItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Item = item;
        var inf = item.Package.Inf;
        Selected = item.Connected;
        Name = item.Devices[0].DisplayName;
        Versions = Join(inf.Provider, inf.DriverVersion?.ToString(), inf.DriverDate?.ToString("d", CultureInfo.CurrentCulture));
        Details = Join(item.Package.OriginalName, item.Devices.Count > 1 ? Strings.Format("Backup_RowDevices", item.Devices.Count) : null);
        var packages = item.Addons.Prepend(item.Package).ToList();
        Bytes = packages.Any(p => p.Size is null) ? null : packages.Sum(p => p.Size!.Value);
        Size = SizeText(Bytes);
    }

    public BackupItem Item { get; }

    /// <summary>The driver with its add-ons; null when one of them could not be measured.</summary>
    public long? Bytes { get; }
}
