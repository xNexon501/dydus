using Dydus.Core.Drivers;

namespace Dydus.Core.Gpu;

public enum GpuChannel
{
    /// <summary>NVIDIA Game Ready driver.</summary>
    GameReady,

    /// <summary>NVIDIA Studio driver.</summary>
    Studio,

    /// <summary>AMD WHQL driver ("Recommended" on AMD's website).</summary>
    Recommended,

    /// <summary>AMD preview driver ("Optional" on AMD's website), not WHQL.</summary>
    Optional,

    /// <summary>
    /// Intel's WHQL driver, from the Microsoft Update Catalog or Intel's own list: Intel's only channel. WHY no beta: only
    /// drivers with Microsoft's signature are installed the PnP way.
    /// </summary>
    Whql,
}

/// <summary>
/// A graphics driver package that a vendor offers for one GPU: NVIDIA's and AMD's own installer, or for Intel a
/// driver package from the Microsoft Update Catalog or Intel's own list (<see cref="Package"/>). Nothing is downloaded to build it; the
/// package's signature is checked after the download.
/// </summary>
public sealed record GpuDriverOffer
{
    public required GpuVendor Vendor { get; init; }

    public required GpuChannel Channel { get; init; }

    /// <summary>The vendor's name for the package, e.g. "GeForce Game Ready Driver".</summary>
    public required string Title { get; init; }

    /// <summary>The version as the vendor shows it, e.g. <c>621.40</c> or <c>26.11.2</c>; for Intel the driver's own version.</summary>
    public required string Version { get; init; }

    /// <summary>AMD only: the internal build, see <see cref="AmdRelease"/>. It decides whether the offer is newer.</summary>
    public string? InternalBuild { get; init; }

    public required DateOnly Date { get; init; }

    /// <summary>
    /// NVIDIA and AMD: the vendor's installer. Null for Intel: its package is a driver like those of the Drivers list
    /// (<see cref="Package"/>), and a catalog package's download link is short-lived, so it is fetched right before the download.
    /// </summary>
    public Uri? DownloadUrl { get; init; }

    /// <summary>
    /// Intel only: the driver package the ranking chose for the GPU, installed the PnP way like a driver from
    /// the Drivers list (no vendor installer runs).
    /// </summary>
    public DriverOffer? Package { get; init; }

    /// <summary>Approximate size of the download in bytes, when the source says.</summary>
    public long? SizeBytes { get; init; }

    public Uri? ReleaseNotesUrl { get; init; }

    public bool IsWhql { get; init; }

    /// <summary>Title with the version, e.g. "AMD Software: Adrenalin Edition 26.11.2"; also the source of its history entries.</summary>
    public string Name => Title.Contains(Version, StringComparison.Ordinal) ? Title : $"{Title} {Version}";

    /// <summary>Where the package comes from, for the user: the installer's host, or the catalog's name.</summary>
    public string DownloadFrom => Package?.Candidate.Source ?? DownloadUrl?.Host ?? "";
}
