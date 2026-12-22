using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Core.Gpu;

public enum GpuUpdateState
{
    /// <summary>
    /// The GPU runs a driver from another provider (e.g. a laptop maker's own package). Never offered: the vendor's
    /// generic package must not replace an OEM driver by default.
    /// </summary>
    NoVendorDriver,

    /// <summary>
    /// The GPU runs no driver, or only Windows' own driver (Microsoft Basic Display Adapter, e.g. right after a clean
    /// removal with DDU). The vendor's package is offered as an install.
    /// </summary>
    NotInstalled,

    UpdateAvailable,

    UpToDate,

    /// <summary>The installed and the offered version can't be compared. Never offered as an update.</summary>
    Unknown,

    /// <summary>
    /// Newer by the vendor's release number, but an earlier attempt showed its driver is not an update for the GPU's
    /// current driver (see <see cref="EarlierRefusal"/>). Not offered again.
    /// </summary>
    NotAnUpdateForThisCard,

    /// <summary>
    /// Intel: the newer package matches the GPU less specifically than its current driver (typically a laptop maker's
    /// customized Intel driver), so it would replace a card-specific driver with a generic one. Not offered.
    /// </summary>
    CardSpecificDriver,

    /// <summary>
    /// AMD: another AMD card of the same model is in the PC. Not offered: Windows would put the driver on both, and only
    /// one of them would get a backup. WHY found before the download: the package is about 1 GB and only refuses then.
    /// </summary>
    IdenticalCards,

    /// <summary>
    /// NVIDIA: the setup would also put the driver on another card in the PC that has a newer one, or one from the PC's maker.
    /// Not offered: there is no switch to leave a card out, and no driver is ever replaced with an older one.
    /// </summary>
    OtherCardInTheWay,
}

/// <summary>Whether a vendor package is an update for a GPU. Never a downgrade: an offer that isn't newer is not one.</summary>
public static class GpuUpdateRule
{
    /// <param name="amdReleaseVersion">AMD only: the <c>ReleaseVersion</c> value of the GPU's driver key, null when absent.</param>
    public static GpuUpdateState Evaluate(GpuDriverOffer offer, Device device, string? amdReleaseVersion)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(device);

        if (HasNoVendorDriver(device) || device.Driver is not { } driver)
        {
            return GpuUpdateState.NotInstalled;
        }

        if (!IsVendorDriver(offer.Vendor, driver.Provider))
        {
            return GpuUpdateState.NoVendorDriver;
        }

        int? order = offer.Vendor switch
        {
            GpuVendor.Nvidia => CompareNvidia(offer, driver),
            GpuVendor.Amd => CompareAmd(offer, amdReleaseVersion),
            GpuVendor.Intel => CompareIntel(offer, driver),
            _ => null,
        };

        return order switch
        {
            null => GpuUpdateState.Unknown,
            <= 0 => GpuUpdateState.UpToDate,

            // A higher version with an older date than the installed driver is the same trap as for INF drivers
            // (a re-release of an old branch): not offered.
            _ when driver.Date is { } installedDate && offer.Date < installedDate => GpuUpdateState.UpToDate,
            _ => GpuUpdateState.UpdateAvailable,
        };
    }

    /// <summary>
    /// Whether an NVIDIA card may get <paramref name="offer"/> because the setup runs for another card: it is an update for it too,
    /// or the driver it has. Never one that is newer, or a laptop maker's.
    /// </summary>
    public static bool MayGetWithAnother(GpuDriverOffer offer, Device device) =>
        Evaluate(offer, device, null) is GpuUpdateState.UpdateAvailable or GpuUpdateState.NotInstalled
        || (device.Driver is { } driver && IsVendorDriver(offer.Vendor, driver.Provider) && CompareNvidia(offer, driver) == 0);

    /// <summary>The GPU has no driver, or only Windows' own basic one; its name is then Windows' name for that driver, not the card's.</summary>
    public static bool HasNoVendorDriver(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.Driver is null || IsWindowsOwn(device.Driver.Provider);
    }

    /// <summary>
    /// The GPU runs its own maker's driver, in step with the options of that driver. False without a driver, with Windows'
    /// own, and with another provider's (a laptop maker's).
    /// </summary>
    public static bool RunsVendorDriver(GpuDevice gpu)
    {
        ArgumentNullException.ThrowIfNull(gpu);
        return gpu.Device.Driver is { } driver && IsVendorDriver(gpu.Vendor, driver.Provider);
    }

    /// <summary>
    /// Windows' basic display driver (provider "Microsoft"). WHY exact: a vendor driver that came through Windows
    /// Update still names its vendor as provider; anything else unknown stays "not offered".
    /// </summary>
    private static bool IsWindowsOwn(string? provider) =>
        provider is not null && provider.Trim().Equals("Microsoft", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// WHY by provider name: Windows' own fallback (Microsoft Basic Display Adapter, provider "Microsoft") also binds to
    /// the GPU's PCI ID, and comparing its version with a vendor release would be meaningless.
    /// </summary>
    private static bool IsVendorDriver(GpuVendor vendor, string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return false;
        }

        string name = vendor switch
        {
            GpuVendor.Nvidia => "NVIDIA",
            GpuVendor.Amd => "Advanced Micro Devices",
            GpuVendor.Intel => "Intel",
            _ => throw new ArgumentOutOfRangeException(nameof(vendor)),
        };

        return provider.Contains(name, StringComparison.OrdinalIgnoreCase)
            || (vendor == GpuVendor.Amd && provider.Trim().Equals("AMD", StringComparison.OrdinalIgnoreCase));
    }

    private static int? CompareNvidia(GpuDriverOffer offer, InstalledDriver driver) =>
        NvidiaVersion.TryParse(offer.Version, out var offered)
        && DriverVersion.TryParse(driver.Version, out var installedVersion)
        && NvidiaVersion.FromDriverVersion(installedVersion) is { } installed
            ? offered.CompareTo(installed)
            : null;

    /// <summary>Intel's offer is a catalog driver package, so its version is the driver's own 4-part version.</summary>
    private static int? CompareIntel(GpuDriverOffer offer, InstalledDriver driver) =>
        DriverVersion.TryParse(offer.Version, out var offered) && DriverVersion.TryParse(driver.Version, out var installed)
            ? offered.CompareTo(installed)
            : null;

    private static int? CompareAmd(GpuDriverOffer offer, string? amdReleaseVersion) =>
        AmdRelease.BuildVersion(offer.InternalBuild) is { } offered && AmdRelease.BuildVersion(amdReleaseVersion) is { } installed
            ? offered.CompareTo(installed)
            : null;
}
