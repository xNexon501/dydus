using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Offline;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Dydus.App;

/// <summary>
/// One driver found for a device of a saved list (step 2 of "PC without internet" on the Tools tab), with a checkbox
/// and, once downloaded, what happened to it.
/// </summary>
public sealed partial class OfflineRow : INotifyPropertyChanged
{
    private string _status = "";
    private bool _problem;

    public OfflineRow(DeviceUpdateCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        Check = check;
        var candidate = check.Best!.Candidate;
        IsNetwork = NetworkAdapters.IsNetworkAdapter(check.Device);

        // WHY storage controllers unticked: the same default as on the Drivers tab (a storage driver that doesn't
        // work can stop Windows from booting); the user can still tick them.
        Selected = !check.ManualOnly;
        Name = check.Device.DisplayName;
        Versions = Strings.Format("Confirm_Item", check.Device.Driver?.Version ?? Strings.Get("Row_NoDriver"), candidate.Version, candidate.Source);
        Details = string.Join("  |  ", new[] { candidate.Title, candidate.Date.ToString("d", CultureInfo.CurrentCulture) }.Where(s => !string.IsNullOrWhiteSpace(s)));
        Size = candidate.SizeBytes is { } bytes ? StoreCleanup.FormatSize(bytes, CultureInfo.CurrentCulture) : Strings.Get("Cleanup_SizeUnknown");
        if (check.ManualOnly)
        {
            _status = Strings.Get("Row_ManualOnly");
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public DeviceUpdateCheck Check { get; }

    /// <summary>Bound two-way to the row's checkbox.</summary>
    public bool? Selected { get; set; }

    /// <summary>False once the package is in the folder or while a download runs.</summary>
    public bool CanSelect { get; set; } = true;

    public bool IsNetwork { get; }

    public Visibility NetworkVisibility => IsNetwork ? Visibility.Visible : Visibility.Collapsed;

    public string Name { get; }

    public string Versions { get; }

    public string Details { get; }

    public string Size { get; }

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

    /// <summary>The package is in the folder already: shown so, and not downloaded again.</summary>
    public void MarkInFolder()
    {
        Selected = false;
        CanSelect = false;
        SetStatus(Strings.Get("Offline_RowAlreadyInFolder"));
    }

    /// <param name="problem">Shown in the caution color (the package was not saved).</param>
    public void SetStatus(string status, bool problem = false)
    {
        _problem = problem;
        Status = status;
        OnPropertyChanged(nameof(StatusBrush));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
