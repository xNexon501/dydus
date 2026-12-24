using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Engine;

namespace Dydus.App;

/// <summary>
/// Devices, problems and reasons in plain words of the UI's language. The exact English texts stay in the logs and in the
/// rows' details.
/// </summary>
internal static class DeviceText
{
    /// <summary>
    /// Earliest year a driver's date is shown for. WHY: Intel dates its chipset packages 1968-07-18 on purpose, so that
    /// Windows prefers any other driver; as a date it only confuses.
    /// </summary>
    private const int FirstRealYear = 2000;

    /// <summary>
    /// The date Windows' own drivers have, whatever their version, so that Windows prefers any other driver. WHY not shown in a
    /// row: it makes a current driver look twenty years old.
    /// </summary>
    private static readonly DateOnly _windowsOwnDate = new(2006, 6, 21);

    /// <summary>
    /// What to call a device, and its own name when that is another one. WHY: without a driver a device has only its bus's
    /// name ("Network Controller", "SM Bus Controller"); the driver offered for it says what it is.
    /// </summary>
    public static (string Name, string? Own) NameOf(Device device, DriverCandidate? offer)
    {
        var naming = PackageNames.NamingOf(device, offer);
        string own = naming.Own ?? Strings.Get("Name_Unknown");
        return naming.Kind == DeviceKind.Other
            ? (naming.Maker is null ? own : Strings.Format("Name_WithMaker", own, naming.Maker), null)
            : (KindName(naming.Kind, naming.Maker), own);
    }

    /// <summary>e.g. "Network adapter (Intel)".</summary>
    public static string KindName(DeviceKind kind, string? maker)
    {
        string name = Strings.Get($"KindName_{kind}");
        return maker is null ? name : Strings.Format("Name_WithMaker", name, maker);
    }

    /// <summary>What the device of a history entry is. Older entries only say it for a graphics card.</summary>
    public static DeviceKind KindOf(HistoryEntry entry) =>
        Enum.TryParse<DeviceKind>(entry.Kind, out var kind) && Enum.IsDefined(kind) ? kind
        : HistoryRuns.CardVendor(entry) is not null ? DeviceKind.Graphics
        : DeviceKind.Other;

    /// <summary>e.g. "The device cannot start (code 10)". Null when the device has no problem.</summary>
    public static string? Problem(Device device) => device.ProblemCode is { } code ? Problem(code) : null;

    public static string Problem(uint code)
    {
        string key = string.Create(CultureInfo.InvariantCulture, $"Problem_{code}");
        string text = Strings.Get(key);
        return Strings.Format("Problem_WithCode", text == key ? Strings.Get("Problem_Other") : text, code);
    }

    /// <summary>Why a driver was not installed, or what is wrong with the device now. Null when there is nothing to add.</summary>
    public static string? Reason(HistoryEntry entry)
    {
        var reason = InstallReasons.Of(entry);
        switch (reason)
        {
            // WHY no reason for a driver that is in: what is left to say then is a technical remark (a certificate, an add-on).
            case not (InstallReason.None or InstallReason.DeviceProblem) when entry.Result is InstallResult.Installed or InstallResult.RebootRequired:
                return Strings.Get("Reason_Remark");

            // WHY nothing: the current driver was left alone on purpose, so nothing went wrong.
            case InstallReason.Other when entry.Result == InstallResult.KeptCurrent:
                return null;
            case InstallReason.None:
                return null;
            case InstallReason.Cancelled:
                return Strings.Get("Result_Cancelled");
            case InstallReason.NoRestorePoint:
                return Strings.Get("Result_NoRestorePoint");
            case InstallReason.DeviceProblem:
                string problem = InstallReasons.ProblemCode(entry) is { } code ? Problem(code) : Strings.Get("Problem_Other");
                return Strings.Format("Reason_DeviceProblem", problem) + " " + Strings.Get("Reason_DeviceProblemFirst");
            default:
                return Strings.Get($"Reason_{reason}");
        }
    }

    /// <summary>That a device has an older driver again than the one <paramref name="entry"/> installed. Empty for none.</summary>
    public static string OlderBack(HistoryEntry? entry) =>
        entry is null ? "" : Strings.Format("Row_OlderBack", GpuRow.VersionOf(entry.New.Release ?? entry.New.Version, entry.New.Provider), entry.Time.ToLocalTime().ToString("d", CultureInfo.CurrentCulture));

    public static string Date(DateOnly? date) =>
        date is { Year: >= FirstRealYear } real ? real.ToString("d", CultureInfo.CurrentCulture) : Strings.Get("Row_NoDate");

    /// <summary>The date for a row. Empty when it is missing or says nothing.</summary>
    public static string RowDate(DateOnly? date) => date is { Year: >= FirstRealYear } && date != _windowsOwnDate ? Date(date) : "";

    /// <summary>In MB, with one decimal below 10. Empty when the source doesn't say.</summary>
    public static string Size(long? bytes) =>
        bytes is not { } known ? ""
        : Strings.Format("Size_Mb", Math.Max(0.1, known / (1024.0 * 1024)).ToString(known < 10L << 20 ? "0.0" : "0", CultureInfo.CurrentCulture));
}
