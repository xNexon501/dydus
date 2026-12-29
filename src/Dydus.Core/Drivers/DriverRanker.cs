using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Drivers;

/// <summary>
/// Decides whether any candidate is a safe update for a device. A candidate must match one of the device's
/// IDs at least as specifically as the installed driver, fit the architecture and OS build, and be newer
/// (never a downgrade; a maker's driver in the place of Windows' general one is no downgrade, see
/// <see cref="MakerFirstClasses"/>); each rejection keeps its <see cref="RejectReason"/>. Pure logic: no I/O, no network.
/// </summary>
public static class DriverRanker
{
    /// <summary>
    /// Storage controller classes (SCSIAdapter, HDC). A bad driver here can make Windows unbootable,
    /// so they are never auto-installed.
    /// </summary>
    public static readonly IReadOnlySet<Guid> BootCriticalClasses = new HashSet<Guid>
    {
        new("4d36e97b-e325-11ce-bfc1-08002be10318"), // SCSIAdapter
        new("4d36e96a-e325-11ce-bfc1-08002be10318"), // HDC
    };

    /// <summary>
    /// Device classes where a maker's driver takes the place of Windows' general one whatever the two version numbers are
    /// (<see cref="ReplacesGeneric"/>): sound, Bluetooth, network, and the software parts of a driver. WHY these: Windows' general
    /// driver there does only what every device of the kind can (sound without the maker's jack detection and effects, a Bluetooth
    /// adapter without its firmware), and for a software part it is an empty stand-in.
    /// <para>
    /// WHY not all classes: storage, USB controllers, card readers, cameras, mice, keyboards and touch screens work by a common
    /// standard. Windows' driver for it is complete and gets its fixes with every Windows update, while the maker's one in the
    /// catalog is often years old. There the maker's driver still has to be newer.
    /// </para>
    /// </summary>
    public static readonly IReadOnlySet<Guid> MakerFirstClasses = new HashSet<Guid>
    {
        new("4d36e96c-e325-11ce-bfc1-08002be10318"), // MEDIA
        new("e0cbf06c-cd8b-4647-bb8a-263b43f0f974"), // Bluetooth
        new("4d36e972-e325-11ce-bfc1-08002be10318"), // Net
        new("5c4c3332-344d-483c-8739-259e934c9cc8"), // SoftwareComponent
    };

    /// <param name="replaceGeneric">
    /// Whether a maker's driver may take the place of Microsoft's generic one in every class (<see cref="ReplacesGeneric"/>), not
    /// only in <see cref="MakerFirstClasses"/>. For restoring a driver backup: it is what the PC ran before.
    /// </param>
    public static DeviceUpdateCheck Check(Device device, TargetPlatform platform, IEnumerable<DriverCandidate> candidates, bool replaceGeneric = false)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(candidates);

        var usableIds = UsableIds(device);
        int? installedIndex = InstalledMatchIndex(device);
        var installedVersion = DriverVersion.ParseOrNull(device.Driver?.Version);
        var installedDate = device.Driver?.Date;
        bool hasDriver = device.Driver is not null;

        var offers = new List<DriverOffer>();
        var rejected = new List<RejectedCandidate>();
        bool anyMatched = false;

        foreach (var candidate in candidates)
        {
            var (reason, offer) = Evaluate(candidate);
            if (reason is { } r)
            {
                rejected.Add(new RejectedCandidate(candidate, r));
            }
            else
            {
                offers.Add(offer!);
            }
        }

        // WHY the match before the version: Windows does the same (Microsoft Learn, "Overview of the Driver Package Selection
        // Process": rank, then date, then version), so a driver made for this very device wins over a newer general one.
        // Offered the other way round, the general one was installed and then hid the right one for good.
        // WHY the version before the date, unlike Windows: a maker's older branch can get a later date than its newest one.
        // WHY a PC maker's package apart, and against the others by version only: its catalog often names just the general ID
        // while the INF inside lists the exact one, so its match says little, and the package was made for this very model.
        // Intel's Wi-Fi and Bluetooth list names general IDs too. WHY each of these sources by itself: one of them may name an ID the
        // other leaves out. A maker's list with the INF's own IDs (Intel's graphics) stands with Microsoft's: on a laptop the driver
        // its maker had made for that board wins over Intel's general one.
        var bySource = offers
            .GroupBy(o => o.Candidate is { Download: not null, ExactIds: false } ? o.Candidate.Source : null)
            .Select(g => g
                .OrderBy(o => o.MatchIndex)
                .ThenByDescending(o => o.Candidate.Version)
                .ThenBy(o => o.Candidate.DateIsRelease)
                .ThenByDescending(o => o.Candidate.Date)
                .ThenBy(o => TiePriority(o.Candidate))
                .First());

        // WHY a published date last among equal versions: it would win every time. The other source also names a stronger hash.
        var best = bySource
            .OrderByDescending(o => o.Candidate.Version)
            .ThenBy(o => o.Candidate.DateIsRelease)
            .ThenByDescending(o => o.Candidate.Date)
            .ThenBy(o => TiePriority(o.Candidate))
            .FirstOrDefault();

        var status = best is not null ? UpdateStatus.UpdateAvailable
            : anyMatched ? UpdateStatus.UpToDate
            : UpdateStatus.NotFound;
        bool manualOnly = device.ClassGuid is { } cls && BootCriticalClasses.Contains(cls);
        return new DeviceUpdateCheck(device, status, best, manualOnly, rejected);

        (RejectReason?, DriverOffer?) Evaluate(DriverCandidate c)
        {
            int index = BestMatchIndex(usableIds, c.HardwareIds);
            if (index < 0)
            {
                return (RejectReason.NoIdMatch, null);
            }

            if (!c.Architectures.Contains(platform.Architecture, StringComparer.OrdinalIgnoreCase))
            {
                return (RejectReason.WrongArchitecture, null);
            }

            if (c.MinOsBuild is not { } minBuild || platform.Build < minBuild)
            {
                return (RejectReason.UnsupportedOs, null);
            }

            // From here on the candidate fits the device and OS: if nothing is newer, the device is up to date.
            anyMatched = true;

            // WHY nothing at all: with a part of the driver's data missing neither "newer" nor "there is a way back" is certain.
            if (device.DriverUnread)
            {
                return (RejectReason.NotNewerVersion, null);
            }

            // WHY not for a restore: a backup holds the build the PC ran before.
            if (!replaceGeneric && RealtekLan.IsOtherBuild(device, c.Version, c.InfName))
            {
                return (RejectReason.OtherBuild, null);
            }

            if (installedIndex is { } current && index > current)
            {
                return (RejectReason.LessSpecificMatch, null);
            }

            if (hasDriver && !((replaceGeneric || IsMakerFirst(device)) && ReplacesGeneric(device, c, usableIds[index])))
            {
                // WHY reject an unparsable installed version: "newer" can't be proven, and never
                // downgrading matters more than offering an update.
                if (installedVersion is not { } iv || c.Version <= iv)
                {
                    return (RejectReason.NotNewerVersion, null);
                }

                if (installedDate is { } id && c.Date < id)
                {
                    return (RejectReason.OlderDate, null);
                }
            }

            return (null, new DriverOffer(c, usableIds[index], index));
        }
    }

    /// <summary>
    /// Whether <paramref name="candidate"/>, matched on <paramref name="matchedId"/>, is the maker's own driver for a
    /// device that runs one of Microsoft's generic drivers: the installed driver ships with Windows, comes from
    /// Microsoft and matched an ID that names no maker (e.g. <c>HDAUDIO\FUNC_01</c>, any HD Audio codec), while the
    /// candidate is not Microsoft's and matched an ID that names the maker. WHY not only compatible IDs: Windows lists
    /// a mouse's generic <c>HID_DEVICE_SYSTEM_MOUSE</c> among its hardware IDs.
    /// <para>
    /// WHY: the two version numbers don't belong to one series. Windows' generic audio driver is 10.0.x, Realtek's
    /// is 6.0.x, so comparing them would refuse the right driver as "older". WHY the IDs decide and not the provider
    /// names alone: one maker writes its name in several ways (Intel, Intel Corporation, Intel(R) Corporation), and
    /// many network drivers that ship with Windows say "Microsoft" but keep the chip maker's version numbers. Those
    /// matched an ID that names the maker, so they are still compared by version and never downgraded.
    /// </para>
    /// </summary>
    public static bool ReplacesGeneric(Device device, DriverCandidate candidate, string matchedId)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentException.ThrowIfNullOrEmpty(matchedId);
        return RunsGeneric(device)
            && !string.IsNullOrWhiteSpace(candidate.Provider)
            && !IsMicrosoft(candidate.Provider)
            && NamesMaker(matchedId);
    }

    /// <summary>
    /// Whether a driver found for <paramref name="id"/> can be an offer for the device although its version is not newer. WHY for
    /// a search: it knows a driver's maker only after asking for its description, and must not leave it out before that.
    /// </summary>
    public static bool MayReplaceGeneric(Device device, string id)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrEmpty(id);
        return IsMakerFirst(device) && RunsGeneric(device) && NamesMaker(id);
    }

    private static bool IsMakerFirst(Device device) => device.ClassGuid is { } cls && MakerFirstClasses.Contains(cls);

    /// <summary>The installed driver ships with Windows, is Microsoft's and matched an ID that names no maker.</summary>
    public static bool RunsGeneric(Device device) =>
        device.Driver is { InfPath: { } inf, MatchingDeviceId: { } installedId } driver
        && !WindowsPath.FileName(inf).StartsWith("oem", StringComparison.OrdinalIgnoreCase)
        && IsMicrosoft(driver.Provider)
        && InstalledMatchIndex(device) is not null
        && !NamesMaker(installedId);

    private static bool IsMicrosoft(string? provider) =>
        provider?.Trim().StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>ACPI vendor IDs of standard devices (a system timer, a lid switch), whoever made the PC.</summary>
    private static readonly string[] _standardVendors = ["PNP", "ACPI", "MSFT"];

    /// <summary>
    /// Whether the device ID names who made the device: <c>VEN_</c> (PCI, HD Audio, ACPI), <c>VID_</c> (USB, HID),
    /// <c>_VID&amp;</c> (Bluetooth services), or a vendor's letters and four hex digits after <c>MONITOR\</c>,
    /// <c>ACPI\</c> or <c>*</c> (<c>MONITOR\GBT2724</c>, <c>ACPI\INT33A1</c>).
    /// </summary>
    public static bool NamesMaker(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (id.Contains("VID_", StringComparison.OrdinalIgnoreCase) || id.Contains("_VID&", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (id.IndexOf("VEN_", StringComparison.OrdinalIgnoreCase) is var vendor and >= 0)
        {
            string rest = id[(vendor + 4)..];
            return !_standardVendors.Any(v => rest.Equals(v, StringComparison.OrdinalIgnoreCase) || rest.StartsWith(v + "&", StringComparison.OrdinalIgnoreCase));
        }

        string? prefix = ((string[])[@"MONITOR\", @"ACPI\", "*"]).FirstOrDefault(p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        string name = prefix is null ? "" : id[prefix.Length..];
        return name.Length is 7 or 8
            && name[..^4].All(char.IsAsciiLetter)
            && name[^4..].All(char.IsAsciiHexDigit)
            && !_standardVendors.Contains(name[..^4], StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Among offers equal in version, date and match: the PC maker's package first (made for this model), then the
    /// Microsoft Update Catalog, then Windows Update. WHY the catalog before Windows Update: Windows Update gives no
    /// download link for drivers, so its offer is fetched from the catalog anyway, with one more lookup. A maker's offer is the one with a download of its own.
    /// </summary>
    private static int TiePriority(DriverCandidate candidate) =>
        candidate.Download is not null ? 0
        : candidate.Source == DriverCandidate.WindowsUpdateSourceName ? 2
        : 1;

    /// <summary>
    /// Hardware IDs, then compatible IDs, most specific first. All compatible IDs only when the device has
    /// no working driver: a compatible-ID driver is a generic fallback, never an upgrade over a real one.
    /// WHY compatible IDs down to the installed match: many vendor INFs (Intel chipset and ME, AMD) list
    /// the plain <c>PCI\VEN_x&amp;DEV_y</c>, which Windows reports as a compatible ID. Without it, a newer
    /// version of the very driver that is installed could never match.
    /// </summary>
    public static IReadOnlyList<string> UsableIds(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var ids = new List<string>(device.HardwareIds);
        if (device.Driver is null || device.ProblemCode == ProblemCodes.FailedInstall)
        {
            ids.AddRange(device.CompatibleIds);
        }
        else if (InstalledMatchIndex(device) is { } installed && installed >= device.HardwareIds.Count)
        {
            ids.AddRange(device.CompatibleIds.Take(installed - device.HardwareIds.Count + 1));
        }

        return ids;
    }

    /// <summary>Position of the installed driver's matching ID among all device IDs, or null when unknown.</summary>
    public static int? InstalledMatchIndex(Device device)
    {
        if (device.Driver?.MatchingDeviceId is not { } matched)
        {
            return null;
        }

        int i = IndexOf(device.HardwareIds, matched);
        if (i >= 0)
        {
            return i;
        }

        i = IndexOf(device.CompatibleIds, matched);
        return i >= 0 ? device.HardwareIds.Count + i : null;
    }

    private static int BestMatchIndex(IReadOnlyList<string> deviceIds, IReadOnlyList<string> candidateIds)
    {
        var set = new HashSet<string>(candidateIds, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < deviceIds.Count; i++)
        {
            if (set.Contains(deviceIds[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], value, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }
}
