using System.Diagnostics;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Sources.Download;
using Dydus.Sources.Gpu;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>The vendor installer is running; it can't be stopped from here.</summary>
public sealed record GpuInstallStarted(Device Device, string Version) : UpdateEvent;

/// <summary>Whether NVIDIA's setup gets the laptop platform controller's driver too (<see cref="NvidiaPcf"/>).</summary>
public sealed record NvidiaPcfDecided(NvidiaPcfDecision Decision) : UpdateEvent;

/// <summary>
/// Installs a graphics card's driver from its maker's package, and what that needs from the driver run. The install itself
/// is <see cref="GpuCardInstall"/>. Needs an elevated process, <see cref="RestorePoint.InitializeComSecurity"/> called
/// before any COM use, and the <see cref="RunLock"/> held by the caller.
/// </summary>
public static class GpuUpdater
{
    /// <summary>
    /// WHY 60 minutes: the vendor installer sets up the display and audio drivers and their services; on a slow disk
    /// that takes a while. Past this the run stops waiting, but the installer is left running (see
    /// <see cref="InstallerProcess"/>).
    /// </summary>
    public static readonly TimeSpan InstallTimeout = TimeSpan.FromMinutes(60);

    /// <summary>Start of the history message when the package turned out to be no update for the card.</summary>
    public const string NotAnUpdatePrefix = "the package is not an update for this card's current driver, so this release is not offered again: ";

    /// <summary>Start of the history message when the new driver is in, but Windows reports a problem with the device.</summary>
    internal const string ProblemAfterInstallStart = "Windows reports a problem with the device now";

    /// <summary>History message when the installer was still running at the timeout.</summary>
    public const string TimedOutReason = "the installer did not finish within 60 minutes and may still be running; check the GPU driver before running it again";

    /// <summary>Installs one card on its own: the Graphics card tab and <c>dydus gpu update</c>.</summary>
    public static Task<UpdateOutcome> RunAsync(CardPlan card, HistoryFile history, UpdateOptions options, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(card);
        var platform = TargetPlatform.FromSystemInfo(SystemInfoReader.Read())
            ?? throw new PlatformNotSupportedException("This Windows architecture is not supported.");
        return Updater.RunAsync([], [card], followUp: null, platform, history, options, progress, log: null, ct);
    }

    /// <summary>
    /// An Intel card as an item of the driver run: its package goes the Drivers list's way (download, SHA-256 or Intel's signature, WHQL
    /// signer, INF checked against the device as it is now, ranking again, backup, PnP install, history). No Intel installer
    /// runs. <c>Refused</c> says why it must not go in.
    /// </summary>
    /// <remarks>
    /// WHY the GPU rule again, as for NVIDIA and AMD: the driver run only ranks the package against the device, and a driver
    /// from another provider (a laptop maker's) installed since the check must stay.
    /// </remarks>
    internal static (DeviceUpdateCheck Item, string? Refused) IntelItem(GpuCheck check, InstallHistory history)
    {
        var offer = check.Offer!;
        var package = offer.Package ?? throw new ArgumentException("An Intel offer without a package can't be installed.", nameof(check));
        var device = check.Gpu.Device;
        string? refused;
        try
        {
            var now = Fresh(check.Gpu);
            device = now?.Device ?? device;
            var state = now is null ? (GpuUpdateState?)null : GpuChecker.Evaluate(now, GpuChannel.Whql, offer, history).State;
            refused = now is null ? "the graphics card is no longer present"
                : GpuCheck.Offered(state) ? null
                : $"the package is no longer an update for the graphics card ({state})";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            refused = ex.Message;
        }

        return (new DeviceUpdateCheck(device, UpdateStatus.UpdateAvailable, package, ManualOnly: false, Rejected: []), refused);
    }

    /// <summary>
    /// The user put the previous driver back after this very release: it is still the newest one, and must not be ticked by
    /// itself again.
    /// </summary>
    public static bool WasRolledBack(InstallHistory history, GpuCheck check)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(check);
        var last = history.Entries.LastOrDefault(e => e.IsDriver
            && string.Equals(e.DeviceInstanceId, check.Gpu.Device.InstanceId, StringComparison.OrdinalIgnoreCase)
            && e.Result is InstallResult.Installed or InstallResult.RebootRequired or InstallResult.RolledBack);
        return last is { Result: InstallResult.RolledBack }
            && last.Source.StartsWith(Rollback.SourcePrefix, StringComparison.Ordinal)
            && check.Offer is { } offer
            && history.Entries.FirstOrDefault(e => e.Id == last.Source[Rollback.SourcePrefix.Length..]) is { } undone
            && (undone.Source == offer.Name || (offer.Package is { } package && undone.Source.EndsWith(" " + package.Candidate.Id, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The warning for a device whose new driver is in, but which Windows says does not work (e.g. code 43); null when
    /// it reports nothing. WHY a warning and not a failed install: the driver did change, so the entry must keep
    /// offering the way back. Which codes count: <see cref="ProblemCodes.MeansNotWorking"/>.
    /// </summary>
    /// <param name="before">The device before the install; without a driver then, there is nothing to roll back to.</param>
    internal static string? ProblemAfterInstall(Device before, Device? after) =>
        after?.ProblemCode is { } code && ProblemCodes.MeansNotWorking(code)
            ? $"{ProblemAfterInstallStart} ({ProblemCodes.Describe(code)}). Restart Windows"
                + (before.Driver?.InfPath is null ? " first" : "; if the problem stays, roll back this update")
            : null;

    /// <summary>Who must have signed the vendor's installer: the check and the log line name the same signer.</summary>
    internal static ExpectedSigner InstallerSigner(GpuVendor vendor) => vendor == GpuVendor.Nvidia ? ExpectedSigner.Nvidia : ExpectedSigner.Amd;

    /// <summary>Null when the file is the vendor's own installer of the offered version; otherwise why not.</summary>
    /// <param name="acceptRevocationOffline">See <see cref="SignatureVerifier.VerifyFile"/>.</param>
    internal static string? InstallerProblem(string installer, GpuDriverOffer offer, bool acceptRevocationOffline = false)
    {
        var signature = SignatureVerifier.VerifyFile(installer, acceptRevocationOffline);
        if (!signature.IsTrusted)
        {
            return $"the installer's signature is {signature.Describe()}";
        }

        if (InstallerSigner(offer.Vendor).Mismatch(signature.Chain) is { } mismatch)
        {
            return $"the installer is not signed by {offer.Vendor}: {mismatch}";
        }

        string? fileVersion = FileVersionInfo.GetVersionInfo(installer).FileVersion;
        return GpuInstaller.InstallerVersionMatches(offer.Vendor, fileVersion, offer.Version) is false
            ? $"the installer is version {fileVersion ?? "(none)"}, not the offered {offer.Version}"
            : null;
    }

    /// <summary>The display INFs of a checked NVIDIA package, unpacked into a new folder in <paramref name="run"/> (about 13 s for 621.47).</summary>
    internal static List<(string Name, DriverInf Inf)> NvidiaInfs(FileStream pin, string run, CancellationToken ct)
    {
        string folder = Directory.CreateDirectory(Path.Combine(run, "infs")).FullName;
        var files = SelfExtractingArchive.ExtractFiles(pin, NvidiaPcf.InfFolder, ".inf", folder, ct);
        return [.. files.Select(f => (Path.GetFileName(f), DriverInf.Load(Path.Combine(folder, f))))];
    }

    /// <summary>
    /// Null when the PC has no NVIDIA platform controller (desktops): nothing is read then. Otherwise the display INFs
    /// come out of the checked package and decide. WHY a failure only says "no": without the
    /// name the install goes on as it always did, the platform controller just keeps the driver it has.
    /// </summary>
    /// <param name="infs">The package's display INFs when they were read already.</param>
    internal static NvidiaPcfDecision? DecidePcf(FileStream pin, Device card, string run, IReadOnlyList<(string Name, DriverInf Inf)>? infs, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        try
        {
            if (!NvidiaPcf.PcHasDevice(DeviceScanner.Scan()))
            {
                return null;
            }

            if (TargetPlatform.FromSystemInfo(SystemInfoReader.Read()) is not { } platform)
            {
                return new(false, "the Windows architecture is not known");
            }

            if (infs is null)
            {
                progress?.Report(new GpuPackageExtracting(card));
                infs = NvidiaInfs(pin, run, ct);
            }

            return NvidiaPcf.Decide(card, infs, platform);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(false, $"the package's display INFs could not be read: {ex.Message}");
        }
    }

    /// <summary>The GPU as a fresh scan sees it, or null when it is gone.</summary>
    internal static GpuDevice? Fresh(GpuDevice gpu) => Among(DeviceScanner.Scan(), gpu);

    internal static GpuDevice? Among(IReadOnlyList<Device> scan, GpuDevice gpu) =>
        GpuDevices.Find(scan).FirstOrDefault(g => string.Equals(g.Device.InstanceId, gpu.Device.InstanceId, StringComparison.OrdinalIgnoreCase));

    /// <param name="after">The device after the install; its driver is the entry's new driver when it changed.</param>
    internal static HistoryEntry Entry(
        HistoryFile history,
        Device device,
        GpuDriverOffer offer,
        InstallResult result,
        string? message,
        RestorePointHandle? point,
        string? backup,
        string? id,
        Device? after)
    {
        var old = device.Driver;

        // WHY the device's own version when it changed: rollback compares the device's driver with the entry's new
        // version, and Windows knows the driver by its 4-part version, not by the vendor's release name. A driver
        // that becomes active only after the restart has no version yet (rollback then accepts any newer driver);
        // the vendor's release stays in the entry's source either way.
        var newDriver = after?.Driver is { } now && now.Version != old?.Version
            ? new HistoryDriver(now.Version, now.Date, now.Provider, now.InfPath)
            : result == InstallResult.RebootRequired
                ? new HistoryDriver(null, null, null, null, offer.Version)
                : new HistoryDriver(offer.Version, offer.Date, null, null);
        return new HistoryEntry(
            id ?? history.Current.NewId(DateTimeOffset.Now),
            DateTimeOffset.Now,
            device.InstanceId,
            device.DisplayName,
            device.HardwareIds.Count > 0 ? device.HardwareIds[0] : device.InstanceId,
            new HistoryDriver(old?.Version, old?.Date, old?.Provider, old?.InfPath),
            newDriver,
            backup,
            offer.Name,
            result,
            message,
            point?.SequenceNumber,
            Kind: nameof(DeviceKind.Graphics));
    }
}
