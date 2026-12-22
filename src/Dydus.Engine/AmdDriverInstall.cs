using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>The driver package is being unpacked from the vendor's installer and checked.</summary>
public sealed record GpuPackageExtracting(Device Device) : UpdateEvent;

/// <summary>A device of the card that the package has a driver for is left as it is, and why.</summary>
public sealed record GpuPartSkipped(Device Device, string Reason) : UpdateEvent;

/// <summary>One device and the verified INF package to install on it.</summary>
internal sealed record AmdTarget(Device Device, VerifiedPackage Package);

/// <param name="Audio">The card's HDMI/DP audio devices the package updates; may be empty.</param>
/// <param name="LeftOut">The parts the user does not want, already taken out of the package.</param>
internal sealed record AmdPlan(AmdTarget Display, IReadOnlyList<AmdTarget> Audio, IReadOnlyList<LeftOutPart> LeftOut);

/// <summary>
/// Installs the display and HDMI audio drivers from an AMD Software (Adrenalin) installer without running it: the
/// driver folders are unpacked from the verified installer into the admin-only work folder, every INF there is
/// checked against Microsoft's WHQL signature, and the drivers go in the Windows PnP way like any other INF update.
/// WHY not AMD's setup: it installs AMD's apps and its user experience program with the driver, and there is no
/// documented way to leave them out.
/// </summary>
internal static class AmdDriverInstall
{
    /// <summary>
    /// Unpacks and verifies the package for <paramref name="gpu"/> and its audio devices as a fresh scan sees them.
    /// Null with <paramref name="notAnUpdate"/> set when the package's display driver is no update for the GPU as it
    /// is now (no INF lists it, or every INF that does ranks lower than the installed driver).
    /// </summary>
    /// <param name="installer">The installer, verified and held open so it can't change.</param>
    /// <param name="packageDirectory">A new, empty, admin-only folder. The parts that are left out go into one next to it.</param>
    /// <param name="chosen">The advanced options; a part whose option is among them is left out.</param>
    /// <exception cref="PackageVerificationException">The package can't be used; the message says why.</exception>
    /// <exception cref="IOException">Unpacking failed for a local reason (e.g. the disk is full).</exception>
    /// <exception cref="UnauthorizedAccessException">Writing the unpacked files was denied.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">The device scan failed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static AmdPlan? Prepare(FileStream installer, string packageDirectory, GpuDevice gpu, GpuDriverOffer offer, IReadOnlyCollection<GpuOption> chosen, IProgress<UpdateEvent>? progress, CancellationToken ct, out string? notAnUpdate)
    {
        var platform = TargetPlatform.FromSystemInfo(SystemInfoReader.Read())
            ?? throw new PackageVerificationException("This system's architecture is not supported.");
        var files = SelfExtractingArchive.ExtractFolders(installer, AmdDriverPackage.Folders, packageDirectory, ct);
        var leftOut = TakeOut(chosen, packageDirectory, ref files, progress);
        var infs = PackageVerifier.ReadInfs(packageDirectory, files, platform, out var unreadable);

        var template = new DriverCandidate
        {
            Source = offer.Name,
            Id = offer.Version,
            Title = offer.Name,
            Version = default,
            Date = offer.Date,
        };

        var scan = DeviceScanner.Scan();
        var device = scan.FirstOrDefault(d => string.Equals(d.InstanceId, gpu.Device.InstanceId, StringComparison.OrdinalIgnoreCase))
            ?? throw new PackageVerificationException("the graphics card is no longer present");
        if (Choose(InFolder(infs, AmdDriverPackage.DisplayFolder), files, device, template, platform, scan, "display driver", out notAnUpdate) is not { } display)
        {
            return null;
        }

        if (AmdDriverPackage.ReleaseMismatch(display.Inf.Inf.File, offer.InternalBuild) is { } mismatch)
        {
            throw new PackageVerificationException(mismatch);
        }

        // The display INF's CopyINF lines bring Crash Defender, Controller Emulation, OpenCL and others: each of
        // those must be Microsoft-signed too (26.11.2's helpers name no further packages).
        PackageVerifier.VerifyImported(packageDirectory, display.Inf, infs, files, unreadable, ExpectedSigner.MicrosoftWhql, ct);

        var audioInfs = InFolder(infs, AmdDriverPackage.AudioFolder);
        var audio = new List<AmdTarget>();
        foreach (var part in GpuPackageComponents.AudioOf(gpu with { Device = device }, scan))
        {
            try
            {
                if (Choose(audioInfs, files, part, template, platform, scan, "HDMI audio driver", out string? noAudioUpdate) is not { } choice)
                {
                    progress?.Report(new GpuPartSkipped(part, noAudioUpdate!));
                    continue;
                }

                if (PackageVerifier.CopiedInfs(choice.Inf).Count > 0)
                {
                    // WHY refuse: the audio INF's own helpers would need the same checks; 26.11.2's has none.
                    throw new PackageVerificationException($"HDMI audio driver: {choice.Inf.RelativePath} brings other driver packages");
                }

                PackageVerifier.VerifyCoverage(packageDirectory, choice.Inf, ExpectedSigner.MicrosoftWhql);
                audio.Add(new AmdTarget(part, Verified(choice, packageDirectory)));
            }
            catch (PackageVerificationException ex)
            {
                // WHY go on without it: the display driver is what the user asked for; an audio driver that is
                // already current (or not in the package) stays as it is.
                progress?.Report(new GpuPartSkipped(part, ex.Message));
            }
        }

        return new AmdPlan(new AmdTarget(device, Verified(display, packageDirectory)), audio, leftOut);
    }

    /// <summary>
    /// Moves the parts the user does not want out of the unpacked package, before anything reads it. WHY moved and not
    /// deleted: an undo needs them.
    /// </summary>
    /// <param name="files">The package's files; the moved ones are taken off the list.</param>
    internal static IReadOnlyList<LeftOutPart> TakeOut(IReadOnlyCollection<GpuOption> chosen, string packageDirectory, ref IReadOnlyList<string> files, IProgress<UpdateEvent>? progress)
    {
        var parts = new List<LeftOutPart>();
        foreach (var part in AmdPart.All.Where(p => chosen.Contains(p.Option)))
        {
            if (part.FindInf(files) is not { } inf)
            {
                progress?.Report(new GpuOptionNote(part.Option, "this release does not have that part"));
                continue;
            }

            string folder = Path.GetDirectoryName(inf.Replace('/', '\\'))!;
            string target = Path.Combine(Directory.CreateDirectory(packageDirectory + "-left-out").FullName, Path.GetFileNameWithoutExtension(part.InfName));
            Directory.Move(Path.Combine(packageDirectory, folder), target);
            files = [.. files.Where(f => !f.Replace('/', '\\').StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase))];
            parts.Add(new LeftOutPart(part, Path.Combine(target, part.InfName)));
        }

        return parts;
    }

    /// <summary>
    /// Installs the display driver, then, only if it went in, the audio drivers; one history entry per device.
    /// WHY audio only after the display driver: both come from the same release, and a new audio driver next to the
    /// old display driver would mix two releases. The same goes for the parts that are left out.
    /// </summary>
    public static void Install(AmdPlan plan, GpuDriverOffer offer, HistoryFile history, RestorePointHandle? point, IProgress<UpdateEvent>? progress, Action<HistoryEntry> record)
    {
        // WHY read before the install: the package writes its own version into the same value.
        string? before = GpuChecker.AmdVersionOf(plan.Display.Device);
        var display = InstallOne(plan.Display, offer, history, point, progress);
        record(WithReleases(display, before, offer.Version));
        foreach (var audio in plan.Audio)
        {
            record(display.Result switch
            {
                InstallResult.Installed or InstallResult.RebootRequired => InstallOne(audio, offer, history, point, progress),

                // WHY not a failure: nothing went wrong, Windows kept the current display driver, so the audio driver
                // stays in step with it.
                InstallResult.KeptCurrent => Updater.Entry(history, audio.Device, audio.Package.Offer, offer.Name, null, InstallResult.KeptCurrent, "not installed, because Windows kept the current display driver", point),
                _ => Updater.Entry(history, audio.Device, audio.Package.Offer, offer.Name, null, InstallResult.Failed, "not installed, because the display driver was not installed", point),
            });
        }

        if (display.Result is InstallResult.Installed or InstallResult.RebootRequired)
        {
            if (plan.LeftOut.Count > 0)
            {
                progress?.Report(new GpuOptionsStarted());
            }

            GpuOptionRun.RemoveParts(plan.Display.Device, plan.LeftOut, offer.Name, history, point, GpuOptionCalls.Windows, record);
        }
    }

    /// <summary>
    /// The plan with its devices as they are now. WHY: other drivers can go in for minutes after the package was checked, and
    /// the backups and the history must be about the devices of this moment. An audio device that is gone or another one now
    /// is left out: the package was not checked for it.
    /// </summary>
    /// <exception cref="PackageVerificationException">The card is not the one the package was checked for, or another device shares its ID now.</exception>
    internal static AmdPlan Refresh(AmdPlan plan, IReadOnlyList<Device> now, IProgress<UpdateEvent>? progress)
    {
        AmdTarget? Fresh(AmdTarget target) =>
            now.FirstOrDefault(d => string.Equals(d.InstanceId, target.Device.InstanceId, StringComparison.OrdinalIgnoreCase)) is { } device
            && device.HardwareIds.SequenceEqual(target.Device.HardwareIds, StringComparer.OrdinalIgnoreCase)
            && InstallPlan.SharingId(device, target.Package.Offer.MatchedId, now).Count == 0
                ? target with { Device = device }
                : null;

        var display = Fresh(plan.Display) ?? throw new PackageVerificationException("the graphics card changed since the package was checked");
        var audio = new List<AmdTarget>();
        foreach (var target in plan.Audio)
        {
            if (Fresh(target) is { } fresh)
            {
                audio.Add(fresh);
            }
            else
            {
                progress?.Report(new GpuPartSkipped(target.Device, "it changed since the package was checked"));
            }
        }

        return plan with { Display = display, Audio = audio };
    }

    /// <summary>
    /// AMD's own versions next to Windows' numbers, so the history reads like the Graphics card tab (26.8.2 -> 26.11.2).
    /// </summary>
    internal static HistoryEntry WithReleases(HistoryEntry display, string? before, string offered) => display with
    {
        Old = display.Old with { Release = before },
        New = display.New with { Release = offered },
    };

    private static HistoryEntry InstallOne(AmdTarget target, GpuDriverOffer offer, HistoryFile history, RestorePointHandle? point, IProgress<UpdateEvent>? progress)
    {
        var (device, package) = target;
        string source = offer.Name;
        string entryId = history.Current.NewId(DateTimeOffset.Now);
        string? backup;

        // WHY before the backup: copying the old driver takes seconds too, and from here on this card is what the run works on.
        progress?.Report(new GpuInstallStarted(device, package.Offer.Candidate.Version.ToString()));
        try
        {
            backup = DriverBackup.Backup(device, entryId);
            history.BeginInstall(Updater.Entry(history, device, package.Offer, source, backup, InstallResult.Failed, null, point, entryId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // WHY skip: without a backup there would be no way back for this device.
            return Updater.Entry(history, device, package.Offer, source, null, InstallResult.Failed, $"backup failed, not installed: {ex.Message}", point);
        }

        var attempt = DriverInstaller.Update(package.Offer.MatchedId, package.InfPath);
        Device? after;
        try
        {
            after = DeviceScanner.Scan().FirstOrDefault(d => string.Equals(d.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase));
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // WHY keep the backup in the entry: Windows may have installed the driver, and the way back must stay.
            return Updater.Entry(history, device, package.Offer, source, backup, InstallResult.Failed, $"the device could not be checked after the install: {ex.Message}", point, entryId);
        }

        var (result, message) = Updater.InfResult(attempt, package.Offer.Candidate.Version, after);
        if (result == InstallResult.Installed)
        {
            message = GpuUpdater.ProblemAfterInstall(device, after);
        }

        return Updater.Entry(history, device, package.Offer, source, backup, result, message, point, entryId);
    }

    /// <summary>
    /// The verified choice for one device, after the shared-ID guard; null with <paramref name="notAnUpdate"/> set
    /// when the package has nothing for the device as it is now.
    /// </summary>
    /// <exception cref="PackageVerificationException">A problem with the package itself.</exception>
    private static PackageChoice? Choose(
        IReadOnlyList<PackageInf> infs,
        IReadOnlyList<string> files,
        Device device,
        DriverCandidate template,
        TargetPlatform platform,
        IReadOnlyList<Device> scan,
        string what,
        out string? notAnUpdate)
    {
        notAnUpdate = null;
        if (PackageCheck.ChooseUpdate(infs, files, device, template, platform, out string? reason, out bool noUpdate) is not { } choice)
        {
            notAnUpdate = noUpdate ? $"{what}: {reason}" : throw new PackageVerificationException($"{what}: {reason}");
            return null;
        }

        // WHY: the PnP update installs on every device with the matched ID; another device sharing it would get the
        // new driver without a backup or history entry (same rule as for other driver updates).
        if (InstallPlan.SharingId(device, choice.Offer.MatchedId, scan) is { Count: > 0 } others)
        {
            throw new PackageVerificationException($"{what}: {SharedIds.Error(others.Count, choice.Offer.MatchedId)}");
        }

        return choice;
    }

    private static VerifiedPackage Verified(PackageChoice choice, string packageDirectory) =>
        new(Path.Combine(packageDirectory, choice.Inf.RelativePath), choice.Offer, packageDirectory);

    private static List<PackageInf> InFolder(IReadOnlyList<PackageInf> infs, string folder)
    {
        string prefix = folder.Replace('/', '\\').Trim('\\') + "\\";
        return [.. infs.Where(i => i.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))];
    }
}
