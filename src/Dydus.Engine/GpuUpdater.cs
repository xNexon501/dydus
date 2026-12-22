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
/// Updates one GPU from its vendor's package: downloads the installer into an admin-only work folder, checks its
/// signature and version, begins a restore point, backs up the current drivers and installs the display driver and
/// the card's HDMI audio driver only. NVIDIA: the installer runs silently with just those two components. AMD: the
/// installer is not run; its driver INFs are unpacked and installed the PnP way (<see cref="AmdDriverInstall"/>).
/// The advanced options the user chose come last (<see cref="GpuOptionRun"/>).
/// Needs an elevated process, <see cref="RestorePoint.InitializeComSecurity"/> called before any COM use, and the
/// <see cref="RunLock"/> held by the caller.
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

    public static async Task<UpdateOutcome> RunAsync(GpuCheck check, HistoryFile history, UpdateOptions options, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(options);
        if (!check.HasUpdate || check.Channel is not { } channel)
        {
            throw new ArgumentException("The check offers no update.", nameof(check));
        }

        var offer = check.Offer!;
        if (offer.Vendor == GpuVendor.Intel)
        {
            return await RunIntelAsync(check, offer, history, options, progress, ct).ConfigureAwait(false);
        }

        var device = check.Gpu.Device;
        var run = SecureDirectory.CreateUnique("work");
        var entries = new List<HistoryEntry>();
        bool keepFolder = false;

        void Record(HistoryEntry entry)
        {
            history.Add(entry);
            entries.Add(entry);
            progress?.Report(new EntryRecorded(entries.Count - 1, entry));
        }

        UpdateOutcome Finish(Device on, InstallResult result, string? message, RestorePointHandle? point, UpdateStop stop = UpdateStop.Completed, string? backup = null, string? id = null, Device? after = null, RestorePointStep? step = null)
        {
            Record(Entry(history, on, offer, result, message, point, backup, id, after));
            return new UpdateOutcome(entries, stop, step?.Result, step?.Error);
        }

        // WHY only once the driver is in: without it the settings would be for the driver the user is leaving.
        void ApplyOptions(RestorePointHandle? point)
        {
            if (entries[0].Result is InstallResult.Installed or InstallResult.RebootRequired)
            {
                GpuOptionRun.ApplySettings(
                    check.Gpu,
                    options.GraphicsOptions,
                    offer.Name,
                    entries.Any(e => e.Result == InstallResult.RebootRequired),
                    history,
                    point,
                    GpuOptionCalls.Windows,
                    progress,
                    Record);
            }
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var firstVerified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restore = RunRestorePoint.BeginAsync(options, "graphics driver update", firstVerified.Task, progress, stop.Token);
        try
        {
            string installer;
            try
            {
                progress?.Report(new DownloadStarted(0, 1, device));
                using var downloader = GpuInstallerDownload.CreateDownloader(offer.Vendor);
                var bytes = progress is null ? null : new Updater.InlineProgress<DownloadProgress>(p => progress.Report(new DownloadProgressed(0, p)));
                var download = GpuInstallerDownload.For(offer);
                installer = await downloader.DownloadAsync(download, run.FullName, ct, bytes).ConfigureAwait(false);
                progress?.Report(new DownloadFinished(0, download, new FileInfo(installer).Length));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Finish(device, InstallResult.Failed, Updater.CancelledReason, null, UpdateStop.Cancelled);
            }
            catch (Exception ex)
            {
                return Finish(device, InstallResult.Failed, ex is OperationCanceledException ? "the download timed out" : ex.Message, null);
            }

            progress?.Report(new VerifyStarted(0));

            // WHY hold the file open (others may read, nobody may write or delete) from the check until the installer
            // has finished: the file that runs is the file that was checked.
            using var pin = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (Verify(installer, offer, check.Gpu, channel, history.Current) is { } problem)
                {
                    return Finish(problem.Device, InstallResult.Failed, problem.Message, null);
                }

                device = Fresh(check.Gpu)?.Device ?? device;
            }
            catch (Exception ex)
            {
                // WHY every exception: like the driver updater, a failed check ends in a history entry, not a crash.
                return Finish(device, InstallResult.Failed, ex.Message, null);
            }

            bool pcf = false;
            try
            {
                if (offer.Vendor == GpuVendor.Nvidia && DecidePcf(pin, device, run.FullName, progress, ct) is { } decision)
                {
                    progress?.Report(new NvidiaPcfDecided(decision));
                    pcf = decision.Pass;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Finish(device, InstallResult.Failed, Updater.CancelledReason, null, UpdateStop.Cancelled);
            }

            AmdPlan? amd = null;
            if (offer.Vendor == GpuVendor.Amd)
            {
                progress?.Report(new GpuPackageExtracting(device));
                try
                {
                    string packageDir = Directory.CreateDirectory(Path.Combine(run.FullName, "package")).FullName;
                    amd = AmdDriverInstall.Prepare(pin, packageDir, check.Gpu with { Device = device }, offer, options.GraphicsOptions, progress, ct, out string? notAnUpdate);
                    if (amd is null)
                    {
                        // WHY KeptCurrent, not Failed: nothing went wrong, the card keeps a driver that ranks at least
                        // as high. The check reads this entry and stops offering the release (EarlierRefusal).
                        return Finish(device, InstallResult.KeptCurrent, $"{NotAnUpdatePrefix}{notAnUpdate}", null);
                    }

                    device = amd.Display.Device;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return Finish(device, InstallResult.Failed, Updater.CancelledReason, null, UpdateStop.Cancelled);
                }
                catch (Exception ex)
                {
                    return Finish(device, InstallResult.Failed, ex is PackageVerificationException ? $"the package was refused: {ex.Message}" : ex.Message, null);
                }
            }

            // WHY only here: for AMD the unpacked package's INFs are checked too, and the log must not say "verified"
            // before a check that can still refuse the package.
            progress?.Report(new PackageVerified(0, Path.GetFileName(installer), InstallerSigner(offer.Vendor).CommonName));
            firstVerified.TrySetResult();

            RestorePointStep step;
            try
            {
                step = await restore.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Finish(device, InstallResult.Failed, Updater.CancelledReason, null, UpdateStop.Cancelled);
            }

            if (step.Stop is { } stopped)
            {
                return stopped == UpdateStop.Cancelled
                    ? Finish(device, InstallResult.Failed, Updater.CancelledReason, null, UpdateStop.Cancelled)
                    : Finish(device, InstallResult.Failed, Updater.NoRestorePointReason, null, UpdateStop.NoRestorePoint, step: step);
            }

            var point = step.Handle;
            if (ct.IsCancellationRequested)
            {
                return Finish(device, InstallResult.Failed, Updater.CancelledReason, point, UpdateStop.Cancelled);
            }

            if (amd is not null)
            {
                AmdDriverInstall.Install(amd, offer, history, point, progress, Record);
                ApplyOptions(point);
                return new UpdateOutcome(entries, UpdateStop.Completed);
            }

            string entryId = history.Current.NewId(DateTimeOffset.Now);
            string? backup;
            try
            {
                backup = DriverBackup.Backup(device, entryId);

                // WHY "restart needed" in the note: that entry names no version, and Windows' number of the new driver is not
                // known before it is in.
                history.BeginInstall(Entry(history, device, offer, InstallResult.RebootRequired, null, point, backup, entryId, after: null));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                return Finish(device, InstallResult.Failed, $"backup failed, not installed: {ex.Message}", point);
            }

            progress?.Report(new GpuInstallStarted(device, offer.Version));
            InstallerRun ran;
            try
            {
                string temp = Directory.CreateDirectory(Path.Combine(run.FullName, "temp")).FullName;
                ran = await InstallerProcess.RunAsync(installer, GpuInstaller.Arguments(offer.Vendor, options.GraphicsOptions, pcf), temp, InstallTimeout).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // WHY every exception, with the backup in the entry: the installer may have started (or been blocked
                // by security software); either way the run must end in a history entry that keeps the way back.
                return Finish(device, InstallResult.Failed, $"the installer could not be run: {ex.Message}", point, backup: backup, id: entryId);
            }

            Device? after;
            try
            {
                after = Fresh(check.Gpu)?.Device;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                keepFolder = ran.TimedOut;
                return Finish(device, InstallResult.Failed, $"the graphics card could not be checked after the install: {ex.Message}", point, backup: backup, id: entryId);
            }

            if (ran.TimedOut)
            {
                // WHY keep the folder: the installer may still be using it.
                keepFolder = true;
                return Finish(device, InstallResult.Failed, TimedOutReason, point, backup: backup, id: entryId, after: after);
            }

            var report = GpuInstaller.Interpret(offer.Vendor, ran.ExitCode!.Value);
            var decided = GpuInstaller.Decide(
                report,
                DriverVersion.ParseOrNull(device.Driver?.Version),
                DriverVersion.ParseOrNull(after?.Driver?.Version),
                after is not null && DeviceRestart.Needed(after));
            var result = decided.Status switch
            {
                GpuInstallStatus.Installed => InstallResult.Installed,
                GpuInstallStatus.RebootRequired => InstallResult.RebootRequired,
                _ => InstallResult.Failed,
            };
            string? message = decided.Message;
            if (result == InstallResult.RebootRequired)
            {
                message ??= Updater.RestartReason;
            }
            else if (result == InstallResult.Installed && ProblemAfterInstall(device, after) is { } problem)
            {
                message = message is null ? problem : $"{message}; {problem}";
            }

            var outcome = Finish(device, result, message, point, backup: backup, id: entryId, after: after);
            ApplyOptions(point);
            return outcome;
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            if (!await RunRestorePoint.EndAsync(restore).ConfigureAwait(false))
            {
                progress?.Report(new RestorePointNotClosed());
            }

            if (!keepFolder)
            {
                try
                {
                    Directory.Delete(run.FullName, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    progress?.Report(new WorkFolderNotDeleted(run.FullName, ex.Message));
                }
            }
        }
    }

    /// <summary>
    /// Intel: the catalog package goes the Drivers list's way (download, SHA-256, WHQL signer, INF checked against the
    /// device as it is now, ranking again, backup, PnP install, history). No Intel installer runs.
    /// </summary>
    private static async Task<UpdateOutcome> RunIntelAsync(GpuCheck check, GpuDriverOffer offer, HistoryFile history, UpdateOptions options, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        var package = offer.Package ?? throw new ArgumentException("An Intel offer without a catalog package can't be installed.", nameof(check));
        var platform = TargetPlatform.FromSystemInfo(SystemInfoReader.Read())
            ?? throw new PlatformNotSupportedException("This Windows architecture is not supported.");

        // WHY the GPU rule again, as for NVIDIA and AMD: the INF updater only ranks the package against the device,
        // and a driver from another provider (a laptop maker's) installed since the check must stay.
        var device = check.Gpu.Device;
        string? refused;
        try
        {
            var now = Fresh(check.Gpu);
            device = now?.Device ?? device;
            var state = now is null ? (GpuUpdateState?)null : GpuChecker.Evaluate(now, GpuChannel.Whql, offer, history.Current).State;
            refused = now is null ? "the graphics card is no longer present"
                : GpuCheck.Offered(state) ? null
                : $"the package is no longer an update for the graphics card ({state})";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            refused = ex.Message;
        }

        if (refused is not null)
        {
            var entry = Updater.Entry(history, device, package, $"{package.Candidate.Source} {package.Candidate.Id}", null, InstallResult.Failed, refused, null);
            history.Add(entry);
            progress?.Report(new EntryRecorded(0, entry));
            return new UpdateOutcome([entry], UpdateStop.Completed);
        }

        var item = new DeviceUpdateCheck(device, UpdateStatus.UpdateAvailable, package, ManualOnly: false, Rejected: []);

        // WHY translate: the GPU tab and `gpu update` disable Stop once the install itself runs, and they listen for
        // the GPU event; a PnP install can't be stopped halfway either.
        var events = progress is null
            ? null
            : new Updater.InlineProgress<UpdateEvent>(e => progress.Report(e is InstallStarted s ? new GpuInstallStarted(s.Device, s.Version.ToString()) : e));
        return await Updater.RunAsync([item], platform, history, options, events, log: null, intelGraphics: true, pack: null, ct).ConfigureAwait(false);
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

    private sealed record VerifyProblem(string Message, Device Device);

    /// <summary>Who must have signed the vendor's installer: the check and the log line name the same signer.</summary>
    private static ExpectedSigner InstallerSigner(GpuVendor vendor) => vendor == GpuVendor.Nvidia ? ExpectedSigner.Nvidia : ExpectedSigner.Amd;

    /// <summary>Null when the file is the vendor's own installer of the offered version; otherwise why not.</summary>
    internal static string? InstallerProblem(string installer, GpuDriverOffer offer)
    {
        var signature = SignatureVerifier.VerifyFile(installer);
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

    /// <summary>Null when the installer may run on the GPU as it is now; otherwise why not.</summary>
    private static VerifyProblem? Verify(string installer, GpuDriverOffer offer, GpuDevice gpu, GpuChannel channel, InstallHistory history)
    {
        if (InstallerProblem(installer, offer) is { } problem)
        {
            return new(problem, gpu.Device);
        }

        // WHY again: the driver may have changed since the check (another tool, Windows Update), and the offer must
        // still be an update for the GPU as it is now.
        if (Fresh(gpu) is not { } now)
        {
            return new("the graphics card is no longer present", gpu.Device);
        }

        var state = GpuChecker.Evaluate(now, channel, offer, history).State;
        return GpuCheck.Offered(state)
            ? null
            : new($"the package is no longer an update for the graphics card ({state})", now.Device);
    }

    /// <summary>
    /// Null when the PC has no NVIDIA platform controller (desktops): nothing is read then. Otherwise the display INFs
    /// come out of the checked package (about 13 s for 621.47) and decide. WHY a failure only says "no": without the
    /// name the install goes on as it always did, the platform controller just keeps the driver it has.
    /// </summary>
    private static NvidiaPcfDecision? DecidePcf(FileStream pin, Device card, string run, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        try
        {
            if (!NvidiaPcf.PcHasDevice(DeviceScanner.Scan()))
            {
                return null;
            }

            progress?.Report(new GpuPackageExtracting(card));
            if (TargetPlatform.FromSystemInfo(SystemInfoReader.Read()) is not { } platform)
            {
                return new(false, "the Windows architecture is not known");
            }

            string folder = Directory.CreateDirectory(Path.Combine(run, "pcf")).FullName;
            var files = SelfExtractingArchive.ExtractFiles(pin, NvidiaPcf.InfFolder, ".inf", folder, ct);
            var infs = files.Select(f => (Path.GetFileName(f), DriverInf.Load(Path.Combine(folder, f)))).ToList();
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
    private static GpuDevice? Fresh(GpuDevice gpu) =>
        GpuDevices.Find(DeviceScanner.Scan()).FirstOrDefault(g => string.Equals(g.Device.InstanceId, gpu.Device.InstanceId, StringComparison.OrdinalIgnoreCase));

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
            point?.SequenceNumber);
    }
}
