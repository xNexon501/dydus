using System.Globalization;
using System.Text;

namespace Dydus.Core.Hardware;

/// <summary>A graphics adapter on the system information page, with its installed driver.</summary>
public sealed record GraphicsAdapter(string Name, string? DriverVersion, DateOnly? DriverDate);

/// <summary>
/// What the system information page shows: Windows, firmware, the computer and its main hardware. Built from local
/// reads only (registry, SetupAPI, kernel32). <see cref="ToText"/> is the English text the page's "Copy" puts on the
/// clipboard; the page itself shows translated labels.
/// </summary>
public sealed record SystemReport
{
    /// <summary>e.g. "Windows 11 Pro".</summary>
    public required string Windows { get; init; }

    /// <summary>e.g. "24H2".</summary>
    public string? DisplayVersion { get; init; }

    /// <summary>e.g. "26100.4061".</summary>
    public required string Build { get; init; }

    public required string Architecture { get; init; }

    public FirmwareKind Firmware { get; init; }

    public bool? SecureBoot { get; init; }

    public string? Manufacturer { get; init; }

    public string? Model { get; init; }

    /// <summary>Null when Windows could not say.</summary>
    public bool? IsLaptop { get; init; }

    /// <summary>Maker and model of the motherboard, e.g. "Gigabyte Technology Co., Ltd. Z590 D".</summary>
    public string? Motherboard { get; init; }

    public string? BiosVendor { get; init; }

    public string? BiosVersion { get; init; }

    public DateOnly? BiosDate { get; init; }

    /// <summary>Processor names, one per different model (a PC with two sockets of the same model has one).</summary>
    public IReadOnlyList<string> Processors { get; init; } = [];

    public int? Cores { get; init; }

    public int? Threads { get; init; }

    public ulong? InstalledMemoryBytes { get; init; }

    public ulong? UsableMemoryBytes { get; init; }

    public IReadOnlyList<GraphicsAdapter> Graphics { get; init; } = [];

    public IReadOnlyList<string> Disks { get; init; } = [];

    public IReadOnlyList<string> Network { get; init; } = [];

    public IReadOnlyList<string> Sound { get; init; } = [];

    public static SystemReport From(SystemInfo system, MachineInfo machine, IEnumerable<Device> devices)
    {
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(machine);
        ArgumentNullException.ThrowIfNull(devices);

        var hardware = devices.Where(IsHardware).ToList();
        return new SystemReport
        {
            Windows = Join(system.OsName, EditionName(system.OsEdition)),
            DisplayVersion = system.OsDisplayVersion,
            Build = system.OsRevision is { } revision
                ? string.Create(CultureInfo.InvariantCulture, $"{system.OsBuild}.{revision}")
                : system.OsBuild.ToString(CultureInfo.InvariantCulture),
            Architecture = system.Architecture,
            Firmware = machine.Firmware,
            SecureBoot = machine.Firmware == FirmwareKind.Uefi ? machine.SecureBoot : null,
            Manufacturer = system.SystemManufacturer,
            Model = system.SystemProductName,
            IsLaptop = machine.IsLaptop,
            Motherboard = NullIfEmpty(Join(system.BaseBoardManufacturer, system.BaseBoardProduct)),
            BiosVendor = system.BiosVendor,
            BiosVersion = system.BiosVersion,
            BiosDate = ParseBiosDate(system.BiosReleaseDate),
            Processors = [.. hardware.Where(d => IsClass(d, "Processor")).Select(d => d.DisplayName.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)],
            Cores = machine.Cores,
            Threads = machine.LogicalProcessors,
            InstalledMemoryBytes = machine.InstalledMemoryBytes,
            UsableMemoryBytes = machine.UsableMemoryBytes,
            Graphics = [.. hardware.Where(d => IsClass(d, "Display"))
                .Select(d => new GraphicsAdapter(d.DisplayName, d.Driver?.Version, d.Driver?.Date))
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)],
            Disks = Names(hardware, "DiskDrive"),
            Network = Names(hardware, "Net"),
            Sound = Names(hardware, "MEDIA"),
        };
    }

    /// <summary>
    /// Whether a device is real hardware on a bus. WHY by enumerator: virtual adapters (Hyper-V switch, Wi-Fi Direct,
    /// kernel debugger, a vendor's streaming audio) are created by software under <c>ROOT</c>, <c>SWD</c> or a GUID
    /// enumerator, and Bluetooth profiles (hands-free audio, PAN) under <c>BTH*</c>; listing them would bury the
    /// actual network card and sound chip.
    /// </summary>
    public static bool IsHardware(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.Enumerator is { Length: > 0 } enumerator
            && !enumerator.Equals("ROOT", StringComparison.OrdinalIgnoreCase)
            && !enumerator.Equals("SWD", StringComparison.OrdinalIgnoreCase)
            && !enumerator.StartsWith("BTH", StringComparison.OrdinalIgnoreCase)
            && !enumerator.StartsWith('{');
    }

    /// <summary>
    /// The edition as Windows Settings names it. WHY a table: the registry <c>EditionID</c> is an internal name
    /// ("Core", "Professional"). Unknown editions are shown as stored.
    /// </summary>
    public static string? EditionName(string? editionId) => editionId switch
    {
        null => null,
        "Core" => "Home",
        "CoreN" => "Home N",
        "CoreSingleLanguage" => "Home Single Language",
        "CoreCountrySpecific" => "Home China",
        "Professional" => "Pro",
        "ProfessionalN" => "Pro N",
        "ProfessionalEducation" => "Pro Education",
        "ProfessionalWorkstation" => "Pro for Workstations",
        "ProfessionalWorkstationN" => "Pro N for Workstations",
        "ProfessionalEducationN" => "Pro Education N",
        "ProfessionalSingleLanguage" => "Pro Single Language",
        "EnterpriseN" => "Enterprise N",
        "EnterpriseS" => "Enterprise LTSC",
        "EnterpriseSN" => "Enterprise LTSC N",
        "EducationN" => "Education N",
        "ServerRdsh" => "Enterprise multi-session",
        "CloudEdition" => "SE",
        "CloudEditionN" => "SE N",
        "IoTEnterpriseS" => "IoT Enterprise LTSC",
        "IoTEnterprise" => "IoT Enterprise",
        _ => editionId,
    };

    /// <summary>The BIOS release date Windows stores as <c>MM/DD/YYYY</c> (SMBIOS format). Null when it isn't that.</summary>
    public static DateOnly? ParseBiosDate(string? text) =>
        DateOnly.TryParseExact(text, "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    /// <summary>Gigabytes with one decimal, counted in 1024³ bytes like Windows Settings ("32.0 GB").</summary>
    /// <param name="bytes">The size.</param>
    /// <param name="culture">Writes the number.</param>
    /// <param name="language">Two-letter code of the language the unit is written in.</param>
    public static string FormatGigabytes(ulong bytes, IFormatProvider culture, string language = "en") =>
        string.Format(culture, "{0:0.0} {1}", bytes / (1024.0 * 1024.0 * 1024.0), SizeUnits.In(language).Gigabytes);

    /// <summary>The report as plain English text, for a bug report.</summary>
    public string ToText()
    {
        var culture = CultureInfo.InvariantCulture;
        var text = new StringBuilder();
        void Line(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                text.Append(culture, $"{label}: {value}").Append("\r\n");
            }
        }

        Line("Windows", JoinComma(Join(Windows, DisplayVersion), $"build {Build}", Architecture));
        Line("Firmware", Firmware switch
        {
            FirmwareKind.Uefi => SecureBoot switch
            {
                true => "UEFI, Secure Boot on",
                false => "UEFI, Secure Boot off",
                null => "UEFI",
            },
            FirmwareKind.LegacyBios => "Legacy BIOS",
            _ => null,
        });
        Line("Computer", NullIfEmpty(Join(Manufacturer, Model)) is { } computer ? Join(computer, IsLaptop switch { true => "(laptop)", false => "(desktop)", null => null }) : null);
        Line("Motherboard", Motherboard);
        Line("BIOS", NullIfEmpty(Join(Join(BiosVendor, BiosVersion), BiosDate is { } date ? $"({date.ToString("yyyy-MM-dd", culture)})" : null)));
        Line("Processor", JoinComma(
            string.Join(" + ", Processors),
            Cores is { } cores ? string.Create(culture, $"{cores} cores") : null,
            Threads is { } threads ? string.Create(culture, $"{threads} threads") : null));
        Line("Memory", JoinComma(
            InstalledMemoryBytes is { } installed ? FormatGigabytes(installed, culture) + " installed" : null,
            UsableMemoryBytes is { } usable ? FormatGigabytes(usable, culture) + " usable" : null));
        foreach (var adapter in Graphics)
        {
            Line("Graphics", Join(adapter.Name, DriverText(adapter, culture)));
        }

        foreach (var disk in Disks)
        {
            Line("Disk", disk);
        }

        foreach (var adapter in Network)
        {
            Line("Network", adapter);
        }

        foreach (var device in Sound)
        {
            Line("Sound", device);
        }

        return text.ToString();
    }

    private static string? DriverText(GraphicsAdapter adapter, IFormatProvider culture)
    {
        var parts = JoinComma(adapter.DriverVersion, adapter.DriverDate is { } date ? date.ToString("yyyy-MM-dd", culture) : null);
        return parts is null ? null : $"(driver {parts})";
    }

    private static bool IsClass(Device device, string className) =>
        string.Equals(device.ClassName, className, StringComparison.OrdinalIgnoreCase);

    // WHY duplicates are kept: two identical disks are two disks.
    private static List<string> Names(List<Device> hardware, string className) =>
        [.. hardware.Where(d => IsClass(d, className)).Select(d => d.DisplayName).Order(StringComparer.OrdinalIgnoreCase)];

    private static string Join(string? first, string? second) =>
        string.Join(' ', new[] { first, second }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));

    private static string? JoinComma(params string?[] parts) =>
        NullIfEmpty(string.Join(", ", parts.Where(s => !string.IsNullOrWhiteSpace(s))));

    private static string? NullIfEmpty(string text) => text.Length == 0 ? null : text;
}
