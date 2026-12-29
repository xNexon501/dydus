using System.Globalization;
using System.Text.RegularExpressions;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.History;

namespace Dydus.Engine;

/// <summary>Why a driver was not installed, or what is wrong after it was, in kinds the app has plain words for.</summary>
public enum InstallReason
{
    /// <summary>Nothing to add: the result says it all.</summary>
    None,

    /// <summary>A reason without words of its own; the log has the details.</summary>
    Other,
    Cancelled,
    NoRestorePoint,

    /// <summary>Windows ranked the package itself and kept the driver it has.</summary>
    WindowsKeptCurrent,

    /// <summary>The package turned out to be no newer than the installed driver.</summary>
    NotNewer,

    /// <summary>Newer, but less exact: the current driver was made for this very device (often by the PC maker).</summary>
    LessSpecific,

    /// <summary>The PC maker's package has no driver package in it, only a setup program.</summary>
    OnlySetup,

    /// <summary>The package does not fit this device or this Windows.</summary>
    NotForDevice,

    /// <summary>Windows Update offers it, but the catalog it would be downloaded from does not have it.</summary>
    NotInCatalog,
    DownloadFailed,

    /// <summary>The server answered, with an error in the place of the file.</summary>
    DownloadRefused,
    DownloadTimedOut,
    NoDiskSpace,

    /// <summary>The download is damaged or not the file the source published.</summary>
    Damaged,

    /// <summary>A missing, broken or unexpected signature.</summary>
    Signature,
    DeviceGone,
    DeviceDisabled,
    SharedId,
    BackupFailed,

    /// <summary>DYDUŚ or Windows stopped in the middle of the install.</summary>
    Interrupted,

    /// <summary>Installed, but Windows reports a problem with the device.</summary>
    DeviceProblem,
}

/// <summary>
/// Reads the reason back from a history entry's message. WHY from the text: the history file keeps the exact English
/// message (hash, signature, Windows' answer), also in entries written by older versions, and the app shows plain words
/// in the user's language next to it.
/// </summary>
public static partial class InstallReasons
{
    /// <summary>In this order: a message can name more than one thing, and the first one is what matters to the user.</summary>
    private static readonly (string Text, InstallReason Reason)[] _texts =
    [
        (GpuUpdater.ProblemAfterInstallStart, InstallReason.DeviceProblem),
        ("Windows ranked the new driver as not better", InstallReason.WindowsKeptCurrent),

        // WHY the reject reason in brackets first: the sentence before it is the same for every one of them.
        ($"({nameof(RejectReason.LessSpecificMatch)})", InstallReason.LessSpecific),
        ($"({nameof(RejectReason.NoIdMatch)})", InstallReason.NotForDevice),
        ($"({nameof(RejectReason.OtherBuild)})", InstallReason.NotForDevice),
        ($"({nameof(RejectReason.WrongArchitecture)})", InstallReason.NotForDevice),
        ($"({nameof(RejectReason.UnsupportedOs)})", InstallReason.NotForDevice),
        (PackageCheck.LeavesDeviceOut, InstallReason.NotForDevice),
        ("has no driver of its own (INF) for this device", InstallReason.OnlySetup),
        ("is not in the Microsoft Update Catalog", InstallReason.NotInCatalog),
        (HistoryFile.InterruptedReason, InstallReason.Interrupted),
        ("backup failed", InstallReason.BackupFailed),
        ("no longer present", InstallReason.DeviceGone),
        ("the device is disabled", InstallReason.DeviceDisabled),
        ("share the ID", InstallReason.SharedId),
        ("Not enough free disk space", InstallReason.NoDiskSpace),
        ("timed out", InstallReason.DownloadTimedOut),
        ("Download took longer", InstallReason.DownloadTimedOut),
        ("Download failed", InstallReason.DownloadFailed),
        ("Download answered HTTP", InstallReason.DownloadRefused),
        ("Microsoft Update Catalog request failed", InstallReason.DownloadFailed),
        ("Microsoft Update Catalog answered", InstallReason.DownloadRefused),
        ("does not match what the source published", InstallReason.Damaged),
        ("is damaged", InstallReason.Damaged),
        ("Could not extract", InstallReason.Damaged),
        ("is not an update for th", InstallReason.NotNewer),
        ("is no longer an update for th", InstallReason.NotNewer),
        ("no INF in the package lists", InstallReason.NotForDevice),
        (PackageCheck.AddonNotDriver, InstallReason.NotForDevice),
        ("does not list this device", InstallReason.NotForDevice),
        ("is not for this version of Windows", InstallReason.NotForDevice),
        (" matches the device on ", InstallReason.NotForDevice),
        ("signature", InstallReason.Signature),
        ("signed", InstallReason.Signature),
        ("is not covered by", InstallReason.Signature),
    ];

    public static InstallReason Of(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return LogLines.Message(entry) switch
        {
            null or "" => InstallReason.None,
            Updater.CancelledReason => InstallReason.Cancelled,
            Updater.NoRestorePointReason => InstallReason.NoRestorePoint,
            var message => _texts
                .Where(t => message.Contains(t.Text, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Reason)
                .FirstOrDefault(InstallReason.Other),
        };
    }

    /// <summary>The device's problem code after the install, when that is what the entry warns about.</summary>
    public static uint? ProblemCode(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Of(entry) == InstallReason.DeviceProblem
            && CodeInMessage().Match(entry.Message!) is { Success: true } match
            && uint.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out uint code)
            ? code
            : null;
    }

    [GeneratedRegex(@"\(Code (\d{1,3})", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CodeInMessage();
}
