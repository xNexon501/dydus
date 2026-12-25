using System.Text.Json.Serialization;

namespace Dydus.Core.Hardware;

/// <summary>
/// Operating system and machine identity. Manufacturer and model are needed for OEM driver catalogs.
/// The PC serial number is deliberately not part of this.
/// </summary>
public sealed record SystemInfo
{
    /// <summary>e.g. <c>10.0.26100</c>. Windows 11 still reports major version 10.</summary>
    public required string OsVersion { get; init; }

    public required int OsBuild { get; init; }

    /// <summary>Update build revision (UBR), the number after the dot in "26100.4061".</summary>
    public int? OsRevision { get; init; }

    /// <summary>e.g. <c>24H2</c>.</summary>
    public string? OsDisplayVersion { get; init; }

    /// <summary>As the registry has it. Says "Windows 10 Pro" on Windows 11 too, see <see cref="WindowsVersion.Number"/>.</summary>
    public string? OsProductName { get; init; }

    /// <summary>e.g. <c>Professional</c>, <c>Core</c>.</summary>
    public string? OsEdition { get; init; }

    /// <summary><c>X64</c> or <c>Arm64</c>.</summary>
    public required string Architecture { get; init; }

    public string? SystemManufacturer { get; init; }

    public string? SystemProductName { get; init; }

    public string? SystemFamily { get; init; }

    public string? SystemSku { get; init; }

    public string? BaseBoardManufacturer { get; init; }

    public string? BaseBoardProduct { get; init; }

    public string? BiosVendor { get; init; }

    public string? BiosVersion { get; init; }

    /// <summary>As stored by Windows, usually <c>MM/DD/YYYY</c>.</summary>
    public string? BiosReleaseDate { get; init; }

    /// <summary>"Windows 11", "Windows 10" or what a later one is called.</summary>
    [JsonIgnore]
    public string OsName => WindowsVersion.Name(OsBuild, OsProductName);
}
