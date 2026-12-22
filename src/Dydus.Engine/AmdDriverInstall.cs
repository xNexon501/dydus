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
internal sealed record AmdTarget(Device Device, VerifiedPackage Package)
{
    /// <summary>
    /// The other AMD cards' HDMI audio devices that get the driver with it. WHY: AMD gives the audio of all its cards one hardware
    /// ID, and Windows installs on every device with the ID.
    /// </summary>
    public IReadOnlyList<Device> Together { get; init; } = [];
}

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
        if (Choose(InFolder(infs, AmdDriverPackage.DisplayFolder), files, device, template, platform, "display driver", out notAnUpdate) is not { } display)
        {
            return null;
        }

        // WHY: the PnP update installs on every device with the matched ID; another card sharing it would get the new driver
        // without a backup or history entry (same rule as for other driver updates).
        if (InstallPlan.SharingId(device, display.Offer.MatchedId, scan) is { Count: > 0 } twins)
        {
            throw new PackageVerificationException($"display driver: {SharedIds.Error(twins.Count, display.Offer.MatchedId)}");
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
        var allAudio = CardAudio(scan);
        foreach (var part in GpuPackageComponents.AudioOf(gpu with { Device = device }, scan))
        {
            if (audio.Any(a => a.Together.Any(d => Same(d, part))))
            {
                continue;
            }

            try
            {
                PackageChoice? For(Device d, out string? notAnUpdate) => Choose(audioInfs, files, d, template, platform, "HDMI audio driver", out notAnUpdate);
                if (For(part, out string? noAudioUpdate) is not { } choice)
                {
                    progress?.Report(new GpuPartSkipped(part, noAudioUpdate!));
                    continue;
                }

                if (PackageVerifier.CopiedInfs(choice.Inf).Count > 0)
                {
                    // WHY refuse: the audio INF's own helpers would need the same checks; 26.11.2's has none.
                    throw new PackageVerificationException($"HDMI audio driver: {choice.Inf.RelativePath} brings other driver packages");
                }

                var together = Together(part, choice.Offer, scan, allAudio, d => For(d, out _) is { } same && same.Inf == choice.Inf ? same.Offer.MatchedId : null);
                PackageVerifier.VerifyCoverage(packageDirectory, choice.Inf, ExpectedSigner.MicrosoftWhql);
                audio.Add(new AmdTarget(part, Verified(choice, packageDirectory)) { Together = together });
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
        var display = InstallOn(plan.Display, offer, history, point, CardCalls.Windows, progress)[0];
        record(WithReleases(display, before, offer.Version));
        foreach (var audio in plan.Audio)
        {
            IReadOnlyList<HistoryEntry> entries = display.Result switch
            {
                InstallResult.Installed or InstallResult.RebootRequired => InstallOn(audio, offer, history, point, CardCalls.Windows, progress),

                // WHY not a failure: nothing went wrong, Windows kept the current display driver, so the audio driver
                // stays in step with it.
                InstallResult.KeptCurrent => [Updater.Entry(history, audio.Device, audio.Package.Offer, offer.Name, null, InstallResult.KeptCurrent, "not installed, because Windows kept the current display driver", point)],
                _ => [Updater.Entry(history, audio.Device, audio.Package.Offer, offer.Name, null, InstallResult.Failed, "not installed, because the display driver was not installed", point)],
            };
            foreach (var entry in entries)
            {
                record(entry);
            }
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
        var allAudio = CardAudio(now);
        Device? Fresh(Device before) =>
            now.FirstOrDefault(d => Same(d, before)) is { } device && device.HardwareIds.SequenceEqual(before.HardwareIds, StringComparer.OrdinalIgnoreCase) ? device : null;

        var display = Fresh(plan.Display.Device) is { } card && InstallPlan.SharingId(card, plan.Display.Package.Offer.MatchedId, now).Count == 0
            ? plan.Display with { Device = card }
            : throw new PackageVerificationException("the graphics card changed since the package was checked");
        var audio = new List<AmdTarget>();
        foreach (var target in plan.Audio)
        {
            string? problem = "it changed since the package was checked";
            if (Fresh(target.Device) is { } device)
            {
                try
                {
                    // WHY asked: another AMD card of this run may have brought it already.
                    problem = HasDriver(device, target.Package.Offer) ? "it has this driver already" : null;
                    if (problem is null)
                    {
                        // WHY only the ones that were checked: a device that is new among them was not.
                        audio.Add(target with
                        {
                            Device = device,
                            Together = Together(device, target.Package.Offer, now, allAudio, d => target.Together.Any(t => Fresh(t) is { } same && Same(same, d)) ? target.Package.Offer.MatchedId : null),
                        });
                    }
                }
                catch (PackageVerificationException ex)
                {
                    problem = ex.Message;
                }
            }

            if (problem is not null)
            {
                progress?.Report(new GpuPartSkipped(target.Device, problem));
            }
        }

        return plan with { Display = display, Audio = audio };
    }

    /// <summary>The HDMI audio devices of all AMD cards in the PC.</summary>
    private static List<Device> CardAudio(IReadOnlyList<Device> scan) =>
        [.. GpuDevices.Find(scan).Where(g => g.Vendor == GpuVendor.Amd).SelectMany(g => GpuPackageComponents.AudioOf(g, scan)).DistinctBy(d => d.InstanceId, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The other devices Windows puts <paramref name="offer"/> on together with <paramref name="device"/>. Ones that have this
    /// driver already are not among them: Windows leaves those alone.
    /// </summary>
    /// <param name="cardAudio">The HDMI audio devices of AMD cards: only those may be among them.</param>
    /// <param name="matchedId">The ID the same INF is an update for a device on; null when it is none.</param>
    /// <exception cref="PackageVerificationException">
    /// A device among them must not get the driver. WHY also one it is no update for: Windows compares dates before versions, so it
    /// could put an older version on it.
    /// </exception>
    internal static IReadOnlyList<Device> Together(Device device, DriverOffer offer, IReadOnlyList<Device> scan, IReadOnlyCollection<Device> cardAudio, Func<Device, string?> matchedId)
    {
        var others = InstallPlan.SharingId(device, offer.MatchedId, scan).Where(d => !HasDriver(d, offer)).ToList();
        int refused = others.Count(d => !cardAudio.Any(a => Same(a, d)) || !string.Equals(matchedId(d), offer.MatchedId, StringComparison.OrdinalIgnoreCase));
        return refused == 0 ? others : throw new PackageVerificationException($"HDMI audio driver: {SharedIds.Error(refused, offer.MatchedId)}");
    }

    private static bool HasDriver(Device device, DriverOffer offer) =>
        DriverVersion.ParseOrNull(device.Driver?.Version) == offer.Candidate.Version && device.Driver?.Date >= offer.Candidate.Date;

    private static bool Same(Device a, Device b) => string.Equals(a.InstanceId, b.InstanceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// AMD's own versions next to Windows' numbers, so the history reads like the Graphics card tab (26.8.2 -> 26.11.2).
    /// </summary>
    internal static HistoryEntry WithReleases(HistoryEntry display, string? before, string offered) => display with
    {
        Old = display.Old with { Release = before },
        New = display.New with { Release = offered },
    };

    /// <summary>
    /// Installs the package on the target's device and those that get it together with it, all backed up first; one history
    /// entry for each, the target's own first.
    /// </summary>
    internal static IReadOnlyList<HistoryEntry> InstallOn(AmdTarget target, GpuDriverOffer offer, HistoryFile history, RestorePointHandle? point, CardCalls calls, IProgress<UpdateEvent>? progress)
    {
        var package = target.Package;
        var version = package.Offer.Candidate.Version;
        IReadOnlyList<Device> devices = [target.Device, .. target.Together];
        var ids = new List<string>();
        IReadOnlyList<string?> backups = [];
        HistoryEntry EntryOf(int i, InstallResult result, string? message) =>
            Updater.Entry(history, devices[i], package.Offer, offer.Name, backups.ElementAtOrDefault(i), result, message, point, ids[i]);
        IReadOnlyList<HistoryEntry> All(InstallResult result, string? message) => [.. devices.Select((_, i) => EntryOf(i, result, message))];

        foreach (var device in devices)
        {
            // WHY before the backup: copying the old driver takes seconds too, and from here on this card is what the run works on.
            progress?.Report(new GpuInstallStarted(device, version.ToString()));
            ids.Add(history.Current.NewId(DateTimeOffset.Now, ids));
        }

        try
        {
            backups = calls.BackUp(devices, ids);
            history.BeginInstall(All(InstallResult.Failed, null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // WHY skip: without a backup there would be no way back for this device.
            calls.DeleteUnused(backups, []);
            backups = [];
            return All(InstallResult.Failed, $"backup failed, not installed: {ex.Message}");
        }

        IReadOnlyList<Device> now;
        InstallAttempt attempt;
        try
        {
            now = calls.Scan();
            attempt = calls.Update(package.Offer.MatchedId, package.InfPath, now);
            now = calls.ScanAfter(devices);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // WHY keep the backup in the entry: Windows may have installed the driver, and the way back must stay.
            return All(InstallResult.Failed, $"the device could not be checked after the install: {ex.Message}");
        }

        return [.. devices.Select((device, i) =>
        {
            var after = now.FirstOrDefault(d => Same(d, device));
            var (result, message) = Updater.InfResult(attempt, version, after);
            if (i > 0 && result == InstallResult.Failed && attempt.Outcome == InstallOutcome.Installed && after is not null && after.Driver == device.Driver)
            {
                // WHY not a failure: the call went well for the first device, and Windows left this one alone on purpose.
                (result, message) = Updater.InfResult(new InstallAttempt(InstallOutcome.NotBetter, false, null), version, after);
            }

            return EntryOf(i, result, result == InstallResult.Installed ? GpuUpdater.ProblemAfterInstall(device, after) : message);
        })];
    }

    /// <summary>
    /// The choice for one device; null with <paramref name="notAnUpdate"/> set when the package has nothing for the device as it is
    /// now. The caller still has to look for others that share the ID.
    /// </summary>
    /// <exception cref="PackageVerificationException">A problem with the package itself.</exception>
    private static PackageChoice? Choose(
        IReadOnlyList<PackageInf> infs,
        IReadOnlyList<string> files,
        Device device,
        DriverCandidate template,
        TargetPlatform platform,
        string what,
        out string? notAnUpdate)
    {
        notAnUpdate = null;
        if (PackageCheck.ChooseUpdate(infs, files, device, template, platform, out string? reason, out bool noUpdate) is not { } choice)
        {
            notAnUpdate = noUpdate ? $"{what}: {reason}" : throw new PackageVerificationException($"{what}: {reason}");
            return null;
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
