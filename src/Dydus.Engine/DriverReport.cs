using System.Globalization;
using System.Text;
using Dydus.Core;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Engine;

public enum ReportFormat
{
    Text,
    Csv,
}

/// <summary>Where a device stands in the report. The order is the report's order.</summary>
public enum ReportGroup
{
    UpdateAvailable,
    Ignored,
    CheckFailed,
    NotChecked,
    NoUpdateFound,
    UpToDate,
    GraphicsCard,
    GraphicsPackagePart,
}

/// <summary>One device in the driver report.</summary>
/// <param name="HardwareId">The most specific hardware ID, with anything that looks like a MAC address masked.</param>
/// <param name="Problem">Device Manager's problem ("Code 28: ..."), null when the device has none.</param>
public sealed record DriverReportRow(
    ReportGroup Group,
    string Class,
    string Device,
    string? Manufacturer,
    string? InstalledVersion,
    DateOnly? InstalledDate,
    string? Provider,
    string? Inf,
    string? AvailableVersion,
    DateOnly? AvailableDate,
    string? Source,
    string? HardwareId,
    string? Problem,
    string? Note);

/// <summary>
/// The driver report: every device of a check with its installed driver and the update found for it, as English
/// text or CSV. Read-only, made from a finished check. WHY no device instance IDs: USB and disk instance IDs carry
/// serial numbers, and people post these reports on forums.
/// </summary>
public static class DriverReport
{
    private const string NewLine = "\r\n";

    /// <summary>CSV for a <c>.csv</c> file, text for anything else.</summary>
    public static ReportFormat FormatFor(string path) =>
        string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase) ? ReportFormat.Csv : ReportFormat.Text;

    /// <summary>The file name the save dialog and the CLI suggest, e.g. <c>dydus-report-20261211-1430.txt</c>.</summary>
    public static string DefaultFileName(DateTimeOffset created, ReportFormat format) =>
        string.Create(CultureInfo.InvariantCulture, $"dydus-report-{created:yyyyMMdd-HHmm}{(format == ReportFormat.Csv ? ".csv" : ".txt")}");

    /// <summary>
    /// The file's bytes: UTF-8 with a byte order mark. WHY the mark: without it Excel opens a CSV in the ANSI code
    /// page and garbles every non-English device name.
    /// </summary>
    /// <param name="system">The System info lines for the text report's header; null leaves them out.</param>
    /// <param name="listSeparator">CSV separator, the one Windows' regional settings use (Excel splits columns by it).</param>
    public static byte[] Create(
        ReportFormat format, CheckRun run, AppSettings settings, SystemReport? system, DateTimeOffset created, string listSeparator)
    {
        string text = format == ReportFormat.Csv
            ? ToCsv(Rows(run, settings), listSeparator)
            : ToText(run, Rows(run, settings), system, created);
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)];
    }

    /// <summary>Every device of the check, the graphics cards and their package's other devices, in report order.</summary>
    public static IReadOnlyList<DriverReportRow> Rows(CheckRun run, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(settings);

        var rows = new List<DriverReportRow>();
        foreach (var result in run.Results)
        {
            var offer = result.Check?.Best?.Candidate;
            var group = GroupOf(result, settings);
            rows.Add(Row(group, result.Device, group is ReportGroup.UpdateAvailable or ReportGroup.Ignored ? offer : null, NoteFor(result, group)));
        }

        rows.AddRange(run.Gpus.Select(g => Row(ReportGroup.GraphicsCard, g.Device, null, "Checked on the Graphics card tab (dydus gpu)")));
        rows.AddRange(run.GpuComponents.Select(d => Row(ReportGroup.GraphicsPackagePart, d, null, "Updated with the graphics card's driver package")));
        return [.. rows
            .OrderBy(r => r.Group)
            .ThenBy(r => r.Class, StringComparer.InvariantCultureIgnoreCase)
            .ThenBy(r => r.Device, StringComparer.InvariantCultureIgnoreCase)];
    }

    public static string GroupName(ReportGroup group) => group switch
    {
        ReportGroup.UpdateAvailable => "Update available",
        ReportGroup.Ignored => "Update ignored",
        ReportGroup.CheckFailed => "Check failed",
        ReportGroup.NotChecked => "Not checked",
        ReportGroup.NoUpdateFound => "No update found",
        ReportGroup.UpToDate => "Up to date",
        ReportGroup.GraphicsCard => "Graphics card",
        _ => "Part of a graphics driver package",
    };

    private static ReportGroup GroupOf(DeviceResult result, AppSettings settings) => result.Status switch
    {
        DeviceStatus.UpdateAvailable => settings.IgnoreRuleFor(result.Check!) is not null ? ReportGroup.Ignored : ReportGroup.UpdateAvailable,
        DeviceStatus.Error => ReportGroup.CheckFailed,
        DeviceStatus.NotChecked => ReportGroup.NotChecked,
        DeviceStatus.UpToDate => ReportGroup.UpToDate,
        _ => ReportGroup.NoUpdateFound,
    };

    private static string? NoteFor(DeviceResult result, ReportGroup group)
    {
        var notes = new List<string>();
        if (result.Error is { } error)
        {
            notes.Add(error);
        }

        if (group is ReportGroup.UpdateAvailable or ReportGroup.Ignored && result.Check?.ManualOnly == true)
        {
            notes.Add("Storage controller: installed only when picked by hand");
        }

        if (result.Check?.AddonNames is { } addons)
        {
            notes.Add($"The driver is up to date; missing add-on from the driver backup: {addons}");
        }

        if (group == ReportGroup.NotChecked)
        {
            notes.Add("The Microsoft Update Catalog limits requests; run the check again later");
        }
        else if (group is ReportGroup.UpdateAvailable or ReportGroup.Ignored && result.CatalogPending)
        {
            notes.Add("Not looked up in the Microsoft Update Catalog yet; it may have a newer driver");
        }

        return notes.Count > 0 ? string.Join("; ", notes) : null;
    }

    private static DriverReportRow Row(ReportGroup group, Device device, DriverCandidate? offer, string? note) => new(
        group,
        device.ClassDescription ?? device.ClassName ?? "Other devices",
        NameFor(device),
        device.Manufacturer,
        device.Driver?.Version,
        device.Driver?.Date,
        device.Driver?.Provider,
        device.Driver?.InfPath is { } inf ? WindowsPath.FileName(inf) : null,
        offer?.Version.ToString(),
        offer?.Date,
        offer?.Source,
        device.HardwareIds is [var id, ..] ? DumpAnonymizer.ScrubMacAddresses(id) : null,
        device.ProblemCode is not null ? device.StatusText : null,
        note);

    /// <summary>
    /// The device's name, or its class for a device whose name a person chose (Bluetooth headphones named after
    /// their owner, a printer, an audio endpoint). WHY: reports get posted on forums; the hardware ID still says what
    /// the device is. Same rule as the hardware dumps, except for software components (hardware ID <c>SWC\</c>): a
    /// driver package creates them and names them in its INF (e.g. "Realtek Audio Effects Component"), and they get
    /// driver updates of their own.
    /// </summary>
    private static string NameFor(Device device) =>
        DumpAnonymizer.HasPersonalName(device) && !(device.HardwareIds is [var first, ..] && first.StartsWith(@"SWC\", StringComparison.OrdinalIgnoreCase))
            ? $"{device.ClassDescription ?? device.ClassName ?? "Device"} (name not shown)"
            : device.DisplayName;

    private static string ToText(CheckRun run, IReadOnlyList<DriverReportRow> rows, SystemReport? system, DateTimeOffset created)
    {
        var culture = CultureInfo.InvariantCulture;
        var text = new StringBuilder();
        void Line(string line = "") => text.Append(line).Append(NewLine);

        Line($"{ProductInfo.Name} driver report");
        Line(string.Create(culture, $"Created: {created:yyyy-MM-dd HH:mm} (UTC{created:zzz}) by {ProductInfo.Name} {ProductInfo.Version}"));
        if (system is not null)
        {
            // SystemReport.ToText ends every line with CRLF already.
            text.Append(system.ToText());
        }

        Line();
        int devices = rows.Count(r => r.Group < ReportGroup.GraphicsCard);
        int updates = Count(rows, ReportGroup.UpdateAvailable);
        Line(string.Create(culture, $"{devices} devices checked: {updates} {(updates == 1 ? "update" : "updates")} available, "
            + $"{Count(rows, ReportGroup.Ignored)} ignored, {Count(rows, ReportGroup.UpToDate)} up to date, "
            + $"{Count(rows, ReportGroup.NoUpdateFound)} no update found, {Count(rows, ReportGroup.CheckFailed)} failed, "
            + $"{Count(rows, ReportGroup.NotChecked)} not checked."));
        Line("Read-only: no driver was installed and nothing was changed.");

        foreach (var group in rows.GroupBy(r => r.Group))
        {
            Line();
            string title = string.Create(culture, $"{GroupName(group.Key)} ({group.Count()})");
            Line(title);
            Line(new string('=', title.Length));
            foreach (var row in group)
            {
                Line();
                Line(row.Device);
                Field("Class", row.Class);
                Field("Manufacturer", row.Manufacturer);
                Field("Installed", Driver(row.InstalledVersion, row.InstalledDate, row.Provider, row.Inf) ?? "no driver");
                Field("Available", Driver(row.AvailableVersion, row.AvailableDate, row.Source, null));
                Field("Hardware ID", row.HardwareId);
                Field("Problem", row.Problem);
                Field("Note", row.Note);
            }
        }

        var notes = Notes(run);
        if (notes.Count > 0)
        {
            Line();
            Line("Notes");
            Line("=====");
            foreach (string note in notes)
            {
                Line($"- {note}");
            }
        }

        return text.ToString();

        void Field(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                Line($"  {label}: {value}");
            }
        }
    }

    private static int Count(IReadOnlyList<DriverReportRow> rows, ReportGroup group) => rows.Count(r => r.Group == group);

    private static string? Driver(string? version, DateOnly? date, string? by, string? inf)
    {
        if (version is null && date is null)
        {
            return null;
        }

        var parts = new[] { by, inf }.Where(p => !string.IsNullOrWhiteSpace(p));
        string versionText = $"{version ?? "?"} ({Date(date) ?? "no date"})";
        return string.Join(", ", parts.Prepend(versionText));
    }

    private static List<string> Notes(CheckRun run)
    {
        var notes = new List<string>(run.Notes);
        if (run.WuaFailed)
        {
            notes.Add("Windows Update could not be asked, so its drivers are missing from this check.");
        }

        if (run.AcerPack is { } acer)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"Acer lists a driver pack for this {acer.Model} ({Date(acer.Date)}). DYDUŚ checks it only on request (\"Check the Acer pack\", or dydus acer)."));
        }

        foreach (var realtek in run.RealtekLanNotes)
        {
            notes.Add(string.Create(CultureInfo.InvariantCulture,
                $"Realtek has a newer driver for {realtek.Device.DisplayName}: {realtek.Release.PackageVersion} ({Date(realtek.Release.Date)}), installed {realtek.InstalledVersion}. Realtek's site asks for a captcha, so DYDUŚ can't download it."));
        }

        return notes;
    }

    private static string? Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string ToCsv(IReadOnlyList<DriverReportRow> rows, string separator)
    {
        ArgumentException.ThrowIfNullOrEmpty(separator);
        var text = new StringBuilder();
        void Record(params string?[] cells) =>
            text.AppendJoin(separator, cells.Select(c => CsvCell(c, separator))).Append(NewLine);

        Record("Status", "Class", "Device", "Manufacturer", "Installed version", "Installed date", "Provider", "INF",
            "Available version", "Available date", "Source", "Hardware ID", "Problem", "Note");
        foreach (var r in rows)
        {
            Record(GroupName(r.Group), r.Class, r.Device, r.Manufacturer, r.InstalledVersion, Date(r.InstalledDate), r.Provider, r.Inf,
                r.AvailableVersion, Date(r.AvailableDate), r.Source, r.HardwareId, r.Problem, r.Note);
        }

        return text.ToString();
    }

    /// <summary>
    /// One CSV cell (RFC 4180 quoting). WHY the apostrophe: device names and versions come from driver vendors, and a
    /// cell starting with = + - @ (or a tab or carriage return) is run as a formula by Excel. Versions and dates never
    /// start with those, so nothing real is changed.
    /// </summary>
    internal static string CsvCell(string? value, string separator)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        bool quote = value.Contains(separator, StringComparison.Ordinal)
            || value.IndexOfAny(['"', '\r', '\n']) >= 0;
        return quote ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
    }
}
