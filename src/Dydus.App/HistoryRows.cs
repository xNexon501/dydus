using System.Globalization;
using Dydus.Core.Gpu;
using Dydus.Core.History;
using Dydus.Engine;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>One entry in the History tab.</summary>
public sealed partial class HistoryRow
{
    public required string Name { get; init; }

    public required string Versions { get; init; }

    public required string When { get; init; }

    public required string Result { get; init; }

    public string Message { get; init; } = "";

    public Visibility MessageVisibility => Message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public required string Details { get; init; }

    public bool CanRestore { get; init; }

    public Visibility RestoreVisibility => CanRestore ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Entries that changed nothing (failed, cancelled) are dimmed.</summary>
    public double Opacity { get; init; } = 1;

    private HistoryRow(HistoryEntry entry)
    {
        Entry = entry;
    }

    internal HistoryEntry Entry { get; }

    /// <summary>Rows for every entry, newest first.</summary>
    internal static List<HistoryRow> From(InstallHistory history) =>
        [.. history.Entries.Reverse().Select(e => From(e, Rollback.CanRollBack(history, e)))];

    private static HistoryRow From(HistoryEntry e, bool canRestore)
    {
        bool rollback = e.Source.StartsWith(Rollback.SourcePrefix, StringComparison.Ordinal);
        bool reasonInResult = e.Message is Updater.CancelledReason or Updater.NoRestorePointReason;
        return new HistoryRow(e)
        {
            Name = NameOf(e),
            Versions = e.Addon is { } addon
                ? Strings.Format("Versions_Addon", addon)
                : $"{VersionOf(e, e.Old) ?? Strings.Get("Row_None")} -> {VersionOf(e, e.New) ?? "?"}",
            When = e.Time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            Result = ResultOf(e, rollback),

            // WHY the engine's message as is for a rollback: there are no plain words for those; for an install it is in the details.
            Message = reasonInResult ? "" : e.Result == InstallResult.RolledBack || rollback ? e.Message ?? "" : DeviceText.Reason(e) ?? "",
            Details = DetailsOf(e),
            CanRestore = canRestore,
            Opacity = e.Result == InstallResult.Failed ? 0.6 : 1,
        };
    }

    /// <summary>
    /// The maker of the graphics card an entry is about; null for other devices. WHY from the matched PCI ID and the
    /// package: an entry has no device class, and NVIDIA's and AMD's drivers for their PCI devices are only installed for
    /// the card itself. Intel makes many other PCI devices, so its cards are known only by Windows' basic display driver
    /// (display.inf) they had before.
    /// </summary>
    internal static GpuVendor? CardVendor(HistoryEntry e) => PciDeviceId.FromHardwareIds([e.MatchedId])?.Vendor switch
    {
        GpuVendor.Nvidia => GpuVendor.Nvidia,
        GpuVendor.Amd when !e.Source.StartsWith("Microsoft Update Catalog", StringComparison.Ordinal) && !e.Source.StartsWith("AMD chipset", StringComparison.Ordinal) => GpuVendor.Amd,
        GpuVendor.Intel when HadBasicDriver(e) => GpuVendor.Intel,
        _ => null,
    };

    private static bool HadBasicDriver(HistoryEntry e) => string.Equals(e.Old.InfName, "display.inf", StringComparison.OrdinalIgnoreCase);

    /// <summary>WHY not always the device's own name: without its maker's driver a card is called "Microsoft Basic Display Adapter".</summary>
    internal static string NameOf(HistoryEntry e) => CardVendor(e) is { } vendor && (e.Old.Version is null || HadBasicDriver(e))
        ? Strings.Format("Card_Nameless", GpuRow.VendorName(vendor))
        : e.DeviceName;

    /// <summary>The version as the card's maker writes it, as on the Graphics card tab; the details have Windows' version.</summary>
    internal static string? VersionOf(HistoryEntry e, HistoryDriver driver) =>
        driver.Version is { } version && CardVendor(e) == GpuVendor.Nvidia ? GpuRow.VersionOf(version, driver.Provider) : driver.Version;

    private static string ResultOf(HistoryEntry e, bool rollback) => e switch
    {
        { Message: Updater.CancelledReason } => Strings.Get("Result_Cancelled"),
        { Message: Updater.NoRestorePointReason } => Strings.Get("Result_NoRestorePoint"),
        { Result: InstallResult.RolledBack } => Strings.Get("Result_RolledBack"),
        { Result: InstallResult.Failed } when rollback => Strings.Get("Result_RollbackFailed"),
        { Result: InstallResult.Installed } => Strings.Get("Result_Installed"),
        { Result: InstallResult.RebootRequired } => Strings.Get("Result_RebootRequired"),
        { Result: InstallResult.KeptCurrent, Addon: not null } => Strings.Get("Result_AddonKept"),
        { Result: InstallResult.KeptCurrent } => Strings.Get("Result_KeptCurrent"),
        _ => Strings.Get("Result_Failed"),
    };

    private static string DetailsOf(HistoryEntry e) => string.Join('\n',
        $"{Strings.Get("Details_Device")}: {e.DeviceInstanceId}",
        $"{Strings.Get("Details_MatchedId")}: {e.MatchedId}",
        $"{Strings.Get("Details_OldDriver")}: {Driver(e.Old)}",
        $"{Strings.Get("Details_NewDriver")}: {Driver(e.New)}",
        $"{Strings.Get("Details_Source")}: {e.Source}",
        $"{Strings.Get("Details_Backup")}: {e.BackupFolder ?? Strings.Get("Details_NoBackup")}",
        $"{Strings.Get("Details_RestorePoint")}: {e.RestorePoint?.ToString(CultureInfo.InvariantCulture) ?? Strings.Get("Details_None")}",
        $"{Strings.Get("Details_Entry")}: {e.Id}") + (e.Message is { Length: > 0 } message ? $"\n{Strings.Get("Details_Message")}: {message}" : "");

    private static string Driver(HistoryDriver d) => d.Version is null && d.InfName is null
        ? Strings.Get("Row_NoDriver")
        : string.Join(", ", new[] { d.Version, d.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), d.Provider, d.InfName }.Where(s => s is not null));
}
