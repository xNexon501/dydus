namespace Dydus.Core.Drivers;

/// <summary>
/// A driver package some source offers, described by the source's own metadata (checking does not
/// download it). The real INF is validated again before installing.
/// </summary>
public sealed record DriverCandidate
{
    /// <summary>The <see cref="Source"/> of Windows Update's offers.</summary>
    public const string WindowsUpdateSourceName = "Windows Update";

    /// <summary>Source name, e.g. "Microsoft Update Catalog".</summary>
    public required string Source { get; init; }

    /// <summary>Source-specific ID (the catalog update GUID).</summary>
    public required string Id { get; init; }

    public required string Title { get; init; }

    public required DriverVersion Version { get; init; }

    public required DateOnly Date { get; init; }

    /// <summary>
    /// <see cref="Date"/> is the day the package was published, because the source names no date of the driver itself. It is always
    /// later than the driver's, so it says nothing when two sources have the same version.
    /// </summary>
    public bool DateIsRelease { get; init; }

    public string? Provider { get; init; }

    public string? Manufacturer { get; init; }

    /// <summary>Driver class as the source names it, e.g. "Networking".</summary>
    public string? Class { get; init; }

    /// <summary>INF architecture names (<c>amd64</c>, <c>arm64</c>, ...). Empty means unknown.</summary>
    public IReadOnlyList<string> Architectures { get; init; } = [];

    /// <summary>
    /// Lowest Windows build the package targets. Null when the source's OS description wasn't recognized:
    /// such a candidate is never offered.
    /// </summary>
    public int? MinOsBuild { get; init; }

    /// <summary>Hardware/compatible IDs the package supports.</summary>
    public IReadOnlyList<string> HardwareIds { get; init; } = [];

    /// <summary>
    /// <see cref="HardwareIds"/> are the IDs of the INF inside although the package is a maker's (<see cref="Download"/>), so how well
    /// it matches the device is known before the download, as for Microsoft's sources.
    /// </summary>
    public bool ExactIds { get; init; }

    /// <summary>The name of the package's INF. Only known once the package is unpacked, null before.</summary>
    public string? InfName { get; init; }

    /// <summary>Approximate download size in bytes, when known.</summary>
    public long? SizeBytes { get; init; }

    /// <summary>
    /// The package to download, when the source names the file and its hash itself (the PC maker's catalog). Null for
    /// Microsoft's sources: their package is looked up in the Microsoft Update Catalog right before the download.
    /// </summary>
    public PackageDownload? Download { get; init; }

    /// <summary>
    /// The maker's own page about this version, on the maker's own host over HTTPS. Only from a PC maker's catalog; null when it
    /// names none.
    /// </summary>
    public Uri? ReleaseNotes { get; init; }
}
