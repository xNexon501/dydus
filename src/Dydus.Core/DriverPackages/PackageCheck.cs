using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.DriverPackages;

/// <summary>The INF to install from a verified package, and the offer as the INF itself describes it.</summary>
public sealed record PackageChoice(PackageInf Inf, DriverOffer Offer);

/// <summary>
/// Decides, from the package's own INFs, whether a downloaded package may be installed on a device. The source only
/// proposed it; this re-runs every rule on what the signed INF says, against the device as scanned right before the
/// install. Signatures and catalog membership are checked separately (Windows project); this is pure logic.
/// </summary>
public static class PackageCheck
{
    /// <summary>
    /// The one INF that lists <paramref name="offer"/>'s matched ID for this platform, has the offered version, names
    /// a catalog that is in the package, lists only files that are in the package, and still passes the ranker as an
    /// update on the same ID. Never an extension INF (<see cref="CanBeTheDriver"/>). Null with a reason otherwise.
    /// </summary>
    /// <param name="packageFiles">Every file of the extracted package, relative to its folder.</param>
    public static PackageChoice? Choose(
        IReadOnlyList<PackageInf> infs,
        IReadOnlyCollection<string> packageFiles,
        Device device,
        DriverOffer offer,
        TargetPlatform platform,
        out string? reason)
    {
        ArgumentNullException.ThrowIfNull(infs);
        ArgumentNullException.ThrowIfNull(packageFiles);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(platform);

        var files = new HashSet<string>(packageFiles.Select(f => f.Replace('/', '\\')), StringComparer.OrdinalIgnoreCase);
        bool Lists(PackageInf inf) => inf.HardwareIds.Contains(offer.MatchedId, StringComparer.OrdinalIgnoreCase);
        var listing = infs.Select(i => i.For(device)).Where(Lists).ToList();
        if (listing.Count == 0)
        {
            reason = infs.FirstOrDefault(Lists) is { } excluding
                ? $"{excluding.RelativePath} {LeavesDeviceOut} (ExcludeID)"
                : $"no INF in the package lists {offer.MatchedId} for this system";
            return null;
        }

        // WHY refused here too and not only when the offer is made: the source's metadata may not name the class. Windows
        // installs an extension INF on any device with the ID and reports success, whoever made the PC it was written
        // for (seen 2026-12: another PC maker's audio extension on an Acer laptop), while the driver stays as it was.
        if (listing.RemoveAll(i => IsExtension(i.Inf)) > 0 && listing.Count == 0)
        {
            reason = $"the package only has {AddonNotDriver} (extension INF) for {offer.MatchedId}";
            return null;
        }

        if (listing.RemoveAll(i => IsFirmware(i.Inf)) > 0 && listing.Count == 0)
        {
            reason = $"the package only has {FirmwareNotDriver} for {offer.MatchedId}";
            return null;
        }

        if (listing.Count > 1)
        {
            // WHY refuse instead of picking one: Windows would rank them itself, and guessing which one it takes
            // could install something other than what was checked.
            reason = $"{listing.Count} INFs in the package list {offer.MatchedId}";
            return null;
        }

        var inf = listing[0];
        reason = Problem(inf, files, device, offer, platform, out var recheck);
        return reason is null ? new PackageChoice(inf, recheck!) : null;
    }

    /// <summary>The class of extension INFs (Microsoft Learn, "Using an Extension INF File").</summary>
    private static readonly Guid _extensionClass = new("e2f84ce7-8efa-411c-aa69-97454ca4cb57");

    /// <summary>The class of firmware updates (Microsoft Learn, "System-Defined Device Setup Classes Available to Vendors").</summary>
    private static readonly Guid _firmwareClass = new("f2e7dd72-6468-4e36-b6f1-6488f42c1b52");

    /// <summary>In the reason when a package brings no driver for the device, only an extension INF.</summary>
    public const string AddonNotDriver = "an add-on, not a driver,";

    /// <summary>In the reason when a package brings no driver for the device, only firmware.</summary>
    public const string FirmwareNotDriver = "firmware, not a driver,";

    /// <summary>In the reason when the driver's maker excluded this very device from a driver that fits its chip.</summary>
    public const string LeavesDeviceOut = "leaves this device out";

    /// <summary>True for an extension INF, which adds settings or files to a device that already has its driver.</summary>
    public static bool IsExtension(DriverInf inf)
    {
        ArgumentNullException.ThrowIfNull(inf);
        return inf.ClassGuid == _extensionClass;
    }

    /// <summary>
    /// True for an INF that writes firmware into a device. WHY looked for in the INF too: such a device is left out by its class,
    /// but it gets that from this very INF, and a maker's list may call the package a driver (ASUS: "Parade Retimer Driver"). Firmware
    /// that fails halfway can leave a device that no longer works, and no restore point or rollback takes it back.
    /// </summary>
    public static bool IsFirmware(DriverInf inf)
    {
        ArgumentNullException.ThrowIfNull(inf);
        return inf.ClassGuid == _firmwareClass;
    }

    /// <summary>
    /// True for an INF <see cref="Choose"/> and <see cref="ChooseUpdate"/> may pick as a device's driver: validly signed, not an extension INF and not firmware.
    /// WHY no extension INFs: Windows installs one on top of the device's driver, never as it, so it is no second
    /// candidate for the device (HP's SoftPaqs ship one next to the base INF, for the same hardware ID).
    /// </summary>
    public static bool CanBeTheDriver(DriverInf inf)
    {
        ArgumentNullException.ThrowIfNull(inf);
        return inf.HasValidSignature && !IsExtension(inf) && !IsFirmware(inf);
    }

    /// <summary>
    /// True for an INF a driver backup may keep and restore as a driver's add-on: an extension INF, or the driver of a
    /// software component (every ID it lists for this system starts with <c>SWC\</c>). WHY a rule at all: add-ons go
    /// into the driver store without being matched to a device, so a backup folder someone changed must not bring in
    /// the driver of real hardware that way.
    /// </summary>
    public static bool CanBeAnAddon(PackageInf inf)
    {
        ArgumentNullException.ThrowIfNull(inf);
        return inf.Inf.HasValidSignature
            && (IsExtension(inf.Inf)
                || (inf.HardwareIds.Count > 0 && inf.HardwareIds.All(id => id.StartsWith(@"SWC\", StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>
    /// For a vendor package that comes without a per-device offer (a GPU vendor's installer holds one display INF for
    /// hundreds of cards): the one INF that the ranker accepts as an update for the device, described by the INF
    /// itself, with the same package rules as <see cref="Choose"/>. Null with a reason otherwise.
    /// </summary>
    /// <param name="template">Source, ID and title for the offer; version, date, provider and IDs come from the INF.</param>
    /// <param name="notAnUpdate">
    /// True when an INF in the package lists the device but ranks below its installed driver (not newer, older date,
    /// less specific match) or leaves it out by name; false when null comes from the package itself or from this system
    /// (no usable INF, Windows build, architecture).
    /// </param>
    /// <param name="replaceGeneric">See <see cref="DriverRanker.Check"/>.</param>
    public static PackageChoice? ChooseUpdate(
        IReadOnlyList<PackageInf> infs,
        IReadOnlyCollection<string> packageFiles,
        Device device,
        DriverCandidate template,
        TargetPlatform platform,
        out string? reason,
        out bool notAnUpdate,
        bool replaceGeneric = false)
    {
        ArgumentNullException.ThrowIfNull(infs);
        ArgumentNullException.ThrowIfNull(packageFiles);
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(platform);

        notAnUpdate = false;
        var updates = new List<(PackageInf Inf, DriverOffer Offer)>();
        RejectedCandidate? rejected = null;
        RejectedCandidate? ranked = null;
        PackageInf? excluding = null;
        bool systemMismatch = false;
        var usableIds = DriverRanker.UsableIds(device);
        bool Lists(PackageInf inf) => usableIds.Any(id => inf.HardwareIds.Contains(id, StringComparer.OrdinalIgnoreCase));
        foreach (var listed in infs.Where(i => CanBeTheDriver(i.Inf)))
        {
            var inf = listed.For(device);
            if (!ReferenceEquals(inf, listed) && Lists(listed) && !Lists(inf))
            {
                excluding ??= inf;
                continue;
            }

            if (inf.AsCandidate(template, platform) is not { } candidate)
            {
                continue;
            }

            var check = DriverRanker.Check(device, platform, [candidate], replaceGeneric);
            if (check.Best is { } best)
            {
                updates.Add((inf, best));
            }
            else
            {
                foreach (var why in check.Rejected.Where(r => r.Reason != RejectReason.NoIdMatch))
                {
                    rejected ??= why;
                    if (why.Reason is RejectReason.NotNewerVersion or RejectReason.OlderDate or RejectReason.LessSpecificMatch or RejectReason.OtherBuild)
                    {
                        ranked ??= why;
                    }
                    else
                    {
                        systemMismatch = true;
                    }
                }
            }
        }

        if (updates.Count == 0)
        {
            var shown = ranked ?? rejected;
            reason = shown is null
                ? excluding is not null ? $"{excluding.RelativePath} {LeavesDeviceOut} (ExcludeID)" : "no INF in the package lists this device for this system"
                : $"the package's driver {shown.Candidate.Version} is not an update for this device ({shown.Reason})";

            // WHY only a ranking against the installed driver: that stays true while the card keeps its driver.
            // No usable INF at all (renamed folder, unreadable DriverVer) is a problem with the package, and a
            // Windows build or architecture mismatch can change with a Windows update; neither may hide the release.
            // An INF that leaves the device out does that on every Windows.
            notAnUpdate = (ranked is not null || excluding is not null) && !systemMismatch;
            return null;
        }

        if (updates.Count > 1)
        {
            // WHY refuse: same as in Choose, Windows would pick between them by its own ranking.
            reason = $"{updates.Count} INFs in the package are an update for this device";
            return null;
        }

        var (chosen, offer) = updates[0];
        var files = new HashSet<string>(packageFiles.Select(f => f.Replace('/', '\\')), StringComparer.OrdinalIgnoreCase);
        reason = Problem(chosen, files, device, offer, platform, out var recheck, replaceGeneric);
        return reason is null ? new PackageChoice(chosen, recheck!) : null;
    }

    private static string? Problem(PackageInf inf, HashSet<string> files, Device device, DriverOffer offer, TargetPlatform platform, out DriverOffer? recheck, bool replaceGeneric = false)
    {
        recheck = null;
        if (!inf.Inf.HasValidSignature)
        {
            return $"{inf.RelativePath} is not a Windows NT INF";
        }

        if (inf.Inf.DriverVersion != offer.Candidate.Version)
        {
            return $"{inf.RelativePath} has version {inf.Inf.DriverVersion?.ToString() ?? "none"}, the source offered {offer.Candidate.Version}";
        }

        if (inf.CatalogFile is null)
        {
            return $"{inf.RelativePath} names no catalog file, so it can't be signed";
        }

        if (!files.Contains(inf.CatalogFile))
        {
            return $"catalog {inf.CatalogFile} named by {inf.RelativePath} is not in the package";
        }

        if (inf.SourceFiles.FirstOrDefault(f => !files.Contains(f)) is { } missing)
        {
            return $"{missing} listed by {inf.RelativePath} is not in the package";
        }

        if (inf.AsCandidate(offer.Candidate, platform) is not { } candidate)
        {
            return $"{inf.RelativePath} has no readable DriverVer";
        }

        var check = DriverRanker.Check(device, platform, [candidate], replaceGeneric);
        if (check.Best is not { } best)
        {
            var why = check.Rejected.Count > 0 ? check.Rejected[0].Reason.ToString() : check.Status.ToString();
            return $"{inf.RelativePath} is not an update for this device any more ({why})";
        }

        if (!string.Equals(best.MatchedId, offer.MatchedId, StringComparison.OrdinalIgnoreCase))
        {
            return $"{inf.RelativePath} matches the device on {best.MatchedId}, not on {offer.MatchedId} as checked";
        }

        recheck = best;
        return null;
    }
}
