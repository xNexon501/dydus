using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Core.Gpu;

/// <summary>
/// Turns the ranking of the packages for an Intel GPU, from the Microsoft Update Catalog and from Intel's own list, into the
/// GPU tab's offer and state. WHY both: the catalog has the drivers PC makers had made for their boards, Intel's list has the
/// newest general one, months or years ahead of the catalog for many chips (12 compared on 2026-12-25). The ranking of the
/// Drivers list decides, so the rules stay the same: never a downgrade, never a less specific match than the installed driver.
/// </summary>
public static class IntelOffer
{
    /// <summary>
    /// The offer and its state, or null when neither has a package that fits the GPU at all (wrong IDs, another
    /// architecture or a newer Windows).
    /// </summary>
    public static (GpuDriverOffer Offer, GpuUpdateState State)? From(DeviceUpdateCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        if (check.Best is { } best)
        {
            var offer = ToOffer(best.Candidate, best);

            // WHY the GPU rule on top of the ranking: it keeps a driver from another provider (a laptop maker's own
            // package) and tells an install on Windows' basic display driver from an update.
            return (offer, GpuUpdateRule.Evaluate(offer, check.Device, amdReleaseVersion: null));
        }

        // The newest package the ranking refused against the installed driver, to say what there is.
        var newest = check.Rejected
            .Where(r => r.Reason is RejectReason.NotNewerVersion or RejectReason.OlderDate or RejectReason.LessSpecificMatch || IsGeneral(r, check.Device))
            .OrderByDescending(r => r.Candidate.Version)
            .ThenByDescending(r => r.Candidate.Date)
            .FirstOrDefault();
        if (newest is null)
        {
            return null;
        }

        var shown = ToOffer(newest.Candidate, package: null);

        // WHY "newer" as well: the ranking checks the match before the version, so an older generic package is refused
        // as a less specific match too; for that one the card is simply up to date.
        bool newer = DriverVersion.ParseOrNull(check.Device.Driver?.Version) is { } installed && newest.Candidate.Version > installed;
        var state = GpuUpdateRule.Evaluate(shown, check.Device, amdReleaseVersion: null) switch
        {
            GpuUpdateState.NoVendorDriver => GpuUpdateState.NoVendorDriver,
            _ when newer && (newest.Reason == RejectReason.LessSpecificMatch || IsGeneral(newest, check.Device)) => GpuUpdateState.CardSpecificDriver,
            _ => GpuUpdateState.UpToDate,
        };
        return (shown, state);
    }

    /// <summary>
    /// Intel's own package for the chip, while the installed driver matched on the board. WHY it needs telling apart: the ranking
    /// doesn't look at a device's compatible IDs then, so it answers "not for this device". Only for Intel's list, which was read for
    /// this Windows; a catalog package may be for another one.
    /// </summary>
    private static bool IsGeneral(RejectedCandidate rejected, Device device) =>
        rejected.Reason == RejectReason.NoIdMatch
        && rejected.Candidate is { ExactIds: true } candidate
        && candidate.HardwareIds.Any(id => device.CompatibleIds.Contains(id, StringComparer.OrdinalIgnoreCase));

    /// <param name="package">The package to install; null for one that is only shown.</param>
    private static GpuDriverOffer ToOffer(DriverCandidate candidate, DriverOffer? package) => new()
    {
        Vendor = GpuVendor.Intel,
        Channel = GpuChannel.Whql,
        Title = candidate.Title,
        Version = candidate.Version.ToString(),
        Date = candidate.Date,
        Package = package,
        SizeBytes = candidate.SizeBytes,
        ReleaseNotesUrl = candidate.ReleaseNotes,
        IsWhql = true,
    };
}
