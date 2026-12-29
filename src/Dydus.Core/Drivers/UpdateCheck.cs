using Dydus.Core.Hardware;

namespace Dydus.Core.Drivers;

public enum UpdateStatus
{
    /// <summary>A newer matching driver was found.</summary>
    UpdateAvailable,

    /// <summary>Matching drivers exist, but none is newer than the installed one.</summary>
    UpToDate,

    /// <summary>No source offered a driver for this device.</summary>
    NotFound,
}

public enum RejectReason
{
    /// <summary>None of the candidate's IDs equals one of the device's usable IDs.</summary>
    NoIdMatch,

    WrongArchitecture,

    /// <summary>The OS description wasn't recognized, or the package needs a newer Windows build.</summary>
    UnsupportedOs,

    /// <summary>Version not higher than the installed one.</summary>
    NotNewerVersion,

    /// <summary>Higher version but an older date than the installed driver.</summary>
    OlderDate,

    /// <summary>Matches a less specific ID than the installed driver (would replace an OEM/specific driver with a generic one).</summary>
    LessSpecificMatch,

    /// <summary>The maker's other build of the driver, with other features (<see cref="RealtekLan.IsOtherBuild"/>).</summary>
    OtherBuild,
}

/// <summary>A candidate that passed every rule.</summary>
/// <param name="MatchedId">The device ID the candidate matched on.</param>
/// <param name="MatchIndex">Position of <paramref name="MatchedId"/> in the device's IDs (hardware IDs, then compatible IDs). Lower is more specific.</param>
public sealed record DriverOffer(DriverCandidate Candidate, string MatchedId, int MatchIndex);

public sealed record RejectedCandidate(DriverCandidate Candidate, RejectReason Reason);

/// <summary>Outcome of checking one device against all candidates.</summary>
/// <param name="ManualOnly">Boot-critical class: shown, but never selected for automatic install.</param>
public sealed record DeviceUpdateCheck(
    Device Device,
    UpdateStatus Status,
    DriverOffer? Best,
    bool ManualOnly,
    IReadOnlyList<RejectedCandidate> Rejected)
{
    /// <summary>
    /// Not empty only for a restore from a driver backup: the device's driver stays, these extension INFs are missing.
    /// <see cref="Best"/> is then the first of them.
    /// </summary>
    public IReadOnlyList<DriverOffer> MissingAddons { get; init; } = [];

    /// <summary>
    /// The offer is the maker's driver in the place of Windows' general one, with a version number that is not higher
    /// (<see cref="DriverRanker.ReplacesGeneric"/>). WHY to be said where the user chooses it: "10.0 -> 6.0" looks like a step back.
    /// </summary>
    public bool ReplacesGeneric => MissingAddons.Count == 0
        && Best is { } offer
        && DriverVersion.ParseOrNull(Device.Driver?.Version) is { } installed
        && offer.Candidate.Version <= installed
        && DriverRanker.ReplacesGeneric(Device, offer.Candidate, offer.MatchedId);

    /// <summary>The missing add-ons by name and version, e.g. <c>hdx_gigabyteext_rtk 6.0.9075.1</c>; null for a driver.</summary>
    public string? AddonNames => MissingAddons.Count == 0
        ? null
        : string.Join(", ", MissingAddons.Select(a => $"{WindowsPath.FileName(a.Candidate.Title).Replace(".inf", "", StringComparison.OrdinalIgnoreCase)} {a.Candidate.Version}"));
}
