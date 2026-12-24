using System.Text.Json.Serialization;

namespace Dydus.Core.Hardware;

/// <summary>One present device as reported by SetupAPI/CfgMgr32.</summary>
public sealed record Device
{
    /// <summary>Device instance ID, e.g. <c>PCI\VEN_8086&amp;DEV_A0F0&amp;...\3&amp;11583659&amp;0&amp;A3</c>.</summary>
    public required string InstanceId { get; init; }

    /// <summary><c>DEVPKEY_Device_FriendlyName</c>. Many devices don't have one.</summary>
    public string? FriendlyName { get; init; }

    /// <summary><c>DEVPKEY_Device_DeviceDesc</c>.</summary>
    public string? Description { get; init; }

    public string? Manufacturer { get; init; }

    /// <summary>Bus enumerator, e.g. <c>PCI</c>, <c>USB</c>, <c>HDAUDIO</c>.</summary>
    public string? Enumerator { get; init; }

    /// <summary><c>DEVPKEY_Device_Parent</c>: instance ID of the parent devnode. Null in dumps made before it was read.</summary>
    public string? ParentInstanceId { get; init; }

    /// <summary>
    /// <c>DEVPKEY_Device_Address</c>, the device's address on its bus. For PCI the device number is in the high word
    /// and the function number in the low word.
    /// </summary>
    public uint? Address { get; init; }

    public Guid? ClassGuid { get; init; }

    /// <summary>Setup class name, e.g. <c>Display</c>.</summary>
    public string? ClassName { get; init; }

    /// <summary>Localized class name as Device Manager shows it, e.g. "Display adapters".</summary>
    public string? ClassDescription { get; init; }

    /// <summary>Most specific first. These are what driver INF files match against.</summary>
    public IReadOnlyList<string> HardwareIds { get; init; } = [];

    public IReadOnlyList<string> CompatibleIds { get; init; } = [];

    /// <summary>Raw <c>DN_*</c> flags from <c>CM_Get_DevNode_Status</c>. Null when the call failed.</summary>
    public uint? StatusFlags { get; init; }

    /// <summary><c>CM_PROB_*</c> code (the "Code N" in Device Manager). Null when the device has no problem.</summary>
    public uint? ProblemCode { get; init; }

    /// <summary>Hidden in Device Manager's default view (<c>DN_NO_SHOW_IN_DM</c> or a <c>NoDisplayClass</c> class).</summary>
    public bool IsHidden { get; init; }

    /// <summary>The currently installed driver. Null when none is installed.</summary>
    public InstalledDriver? Driver { get; init; }

    /// <summary>
    /// Windows did not say which driver or extension INFs the device has, so what <see cref="Driver"/> and
    /// <see cref="ExtensionConfigurations"/> lack may be there. WHY kept apart from "none": a package this device uses must not
    /// be deleted as unused, and a driver must not be offered as if there were none. Not in dumps: it is about one read.
    /// </summary>
    [JsonIgnore]
    public bool DriverUnread { get; init; }

    /// <summary>
    /// When the device was last seen by Windows; null when Windows doesn't say. Only of use for a device that is not
    /// connected, and not in dumps: it says when the user had something plugged in.
    /// </summary>
    [JsonIgnore]
    public DateTimeOffset? LastConnected { get; init; }

    /// <summary>
    /// <c>DEVPKEY_Device_ExtendedConfigurationIds</c>: the extension INFs Windows applied to the device, one entry
    /// each, as <c>oem29.inf:USB\VID_1038&amp;PID_1722,DeviceExtension_Install,11/18/2025,1.0.17.0</c> (published INF
    /// name, the ID it matched, install section, date, version). Empty when none were applied, on Windows versions
    /// without the property, and in dumps made before it was read.
    /// </summary>
    public IReadOnlyList<string> ExtensionConfigurations { get; init; } = [];

    /// <summary>Published names (<c>oem&lt;N&gt;.inf</c>) of the extension INFs in <see cref="ExtensionConfigurations"/>.</summary>
    [JsonIgnore]
    public IEnumerable<string> ExtensionInfs => AppliedExtensions.Select(e => e.Inf);

    /// <summary>
    /// The published name and the matched ID of each entry in <see cref="ExtensionConfigurations"/>. A hardware ID never
    /// has a comma (Microsoft Learn, "Device identification strings"), so the first one ends it.
    /// </summary>
    [JsonIgnore]
    public IEnumerable<(string Inf, string MatchedId)> AppliedExtensions =>
        ExtensionConfigurations
            .Select(entry => entry.Split(':', 2))
            .Where(parts => parts.Length == 2 && parts[0].Trim().EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
            .Select(parts => (parts[0].Trim(), parts[1].Split(',')[0].Trim()));

    /// <summary>
    /// Whether the published INF (<c>oem&lt;N&gt;.inf</c>) is the device's driver or one of the extension INFs
    /// applied to it.
    /// </summary>
    public bool UsesInf(string publishedName)
    {
        ArgumentException.ThrowIfNullOrEmpty(publishedName);
        return (Driver?.InfPath is { } inf && string.Equals(WindowsPath.FileName(inf), publishedName, StringComparison.OrdinalIgnoreCase))
            || ExtensionInfs.Contains(publishedName, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The name Device Manager shows: FriendlyName, falling back to DeviceDesc.</summary>
    [JsonIgnore]
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(FriendlyName) ? FriendlyName
        : !string.IsNullOrWhiteSpace(Description) ? Description
        : "Unknown device";

    /// <summary>Short status text, e.g. "OK" or "Code 28: drivers are not installed".</summary>
    [JsonIgnore]
    public string StatusText =>
        ProblemCode is { } code ? ProblemCodes.Describe(code)
        : StatusFlags is null ? "Unknown"
        : "OK";
}
