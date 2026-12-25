using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.Intel;
using Dydus.Sources.Oem;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>
/// A PC maker's driver package (a Dell Update Package, an HP SoftPaq, a Lenovo or an ASUS package), or one of Intel's (Wi-Fi,
/// Bluetooth, graphics, NPU): the package's own installer and the catalog's install command never run. The verified, maker-signed EXE is unpacked into the
/// admin-only work folder, and the INF for the device goes in the Windows PnP way, like any other driver update. All archives
/// are read in process but one kind: Lenovo's (Inno Setup) are not readable by any .NET library, so the Lenovo EXE itself runs,
/// only to unpack (<see cref="UnpackLenovo"/>).
/// </summary>
internal static class OemPackage
{
    /// <summary>WHY 10 minutes: Lenovo's largest driver package on the sample model (WWAN, 295 MB) is a few seconds' work.</summary>
    private static readonly TimeSpan _unpackTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Verifies the downloaded package and picks the INF for <paramref name="device"/> as a fresh scan sees it. Null
    /// with <paramref name="notAnUpdate"/> set when the package has no driver for the device that ranks above the
    /// installed one (the INF decides, not the catalog), or no INF in the package names the device at all.
    /// </summary>
    /// <exception cref="PackageVerificationException">The package can't be used; the message says why.</exception>
    /// <exception cref="IOException">Unpacking failed for a local reason (e.g. the disk is full).</exception>
    /// <exception cref="UnauthorizedAccessException">Writing the unpacked files was denied.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static VerifiedPackage? Prepare(
        string installerPath,
        string packageDirectory,
        Device device,
        DriverOffer offer,
        TargetPlatform platform,
        CancellationToken ct,
        out string? notAnUpdate)
    {
        notAnUpdate = null;
        string source = offer.Candidate.Source;
        string name = Path.GetFileName(installerPath);

        // WHY held open from before the signature check until the archive is unpacked: nothing can change the file
        // in between, so what is unpacked is what was verified.
        using var installer = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var check = SignatureVerifier.VerifyFile(installerPath);
        if (!check.IsTrusted)
        {
            throw new PackageVerificationException($"{name}: {check.Describe()}");
        }

        if (ExpectedSigner.MismatchAll(OemCatalogs.PackageSigners(source), check.Chain) is { } mismatch)
        {
            throw new PackageVerificationException($"{name}: {mismatch}");
        }

        var files = source switch
        {
            LenovoCatalog.SourceName => UnpackLenovo(installerPath, packageDirectory, ct),
            AsusCatalog.SourceName => SelfExtractingArchive.ExtractResource(installer, "ZIP", 103, packageDirectory, ct),
            IntelDriverList.SourceName => IntelPackage.ExtractDrivers(installer, packageDirectory, WorkFolderFor(packageDirectory), ct),
            _ => SelfExtractingArchive.ExtractAll(installer, packageDirectory, ct),
        };
        var infs = PackageVerifier.ReadInfs(packageDirectory, files, platform, out var unreadable);
        return Choose(packageDirectory, files, infs, unreadable, device, offer, platform, ct, out notAnUpdate);
    }

    /// <summary>
    /// The INF to install for <paramref name="device"/> from an unpacked maker package, checked against Microsoft's
    /// WHQL signature. Null with <paramref name="notAnUpdate"/> set as for <see cref="Prepare"/>.
    /// </summary>
    /// <param name="files">Every file of the package, relative to <paramref name="packageDirectory"/>.</param>
    /// <param name="infs">The package's readable INFs, <paramref name="unreadable"/> the others.</param>
    /// <param name="acceptRevocationOffline">See <see cref="SignatureVerifier.VerifyFile"/>.</param>
    /// <exception cref="PackageVerificationException">The package can't be used; the message says why.</exception>
    internal static VerifiedPackage? Choose(
        string packageDirectory,
        IReadOnlyCollection<string> files,
        IReadOnlyList<PackageInf> infs,
        IReadOnlyDictionary<string, string> unreadable,
        Device device,
        DriverOffer offer,
        TargetPlatform platform,
        CancellationToken ct,
        out string? notAnUpdate,
        bool acceptRevocationOffline = false)
    {
        notAnUpdate = null;
        string source = offer.Candidate.Source;

        // WHY ranked again from the INFs: the catalog only proposed the package. The INF that goes in is the one the
        // package itself says is an update for the device as it is now.
        if (PackageCheck.ChooseUpdate(infs, files, device, offer.Candidate, platform, out string? reason, out bool noUpdate) is not { } choice)
        {
            // WHY not a failure when no INF that could be the device's driver names it, on any Windows: makers list
            // devices their own setup handles outside PnP (HP's Intel TXT SoftPaq is listed for ACPI\INTC1025, its INF
            // names only ACPI\INT_TGL_SINIT), or ship only an extension INF for them. Nothing is wrong with the
            // package; DYDUŚ just can't install that one, as it never runs the maker's setup. An INF that names
            // the device only for another Windows version stays a failure: the package doesn't fit this system.
            var ids = DriverRanker.UsableIds(device);
            bool named = infs.Where(i => PackageCheck.CanBeTheDriver(i.Inf)).Any(i => i.Inf.AllDeviceIds().Overlaps(ids));
            bool firmware = !named && infs.Any(i => PackageCheck.IsFirmware(i.Inf) && i.Inf.AllDeviceIds().Overlaps(ids));
            notAnUpdate = noUpdate ? reason
                : firmware ? $"{source}'s package only has {PackageCheck.FirmwareNotDriver} for this device; DYDUŚ never installs firmware"
                : !named ? $"{source}'s package has no driver of its own (INF) for this device; {source}'s setup installs it, and DYDUŚ doesn't run that"
                : throw new PackageVerificationException(reason!);
            return null;
        }

        PackageVerifier.VerifyImported(packageDirectory, choice.Inf, infs, files, unreadable, ExpectedSigner.MicrosoftWhql, ct, acceptRevocationOffline);
        return new VerifiedPackage(Path.Combine(packageDirectory, choice.Inf.RelativePath), choice.Offer, packageDirectory);
    }

    /// <summary>A folder next to the package's, below the run's admin-only work folder, for what is in between.</summary>
    private static string WorkFolderFor(string packageDirectory) =>
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(packageDirectory)))!, "temp")).FullName;

    /// <summary>
    /// Runs a verified Lenovo package with our own fixed arguments to unpack it into <paramref name="packageDirectory"/>
    /// (an empty folder in the admin-only work folder), and lists what it left there. The caller holds the EXE open
    /// without write sharing from the signature check until here, so what runs is what was verified.
    /// <para>
    /// WHY these arguments: <c>/EXTRACT=YES</c> is the switch Lenovo's descriptors use to unpack without installing
    /// ("Inno Setup Modified by Lenovo"); never the descriptor's own command line. <c>/VERYSILENT</c> and
    /// <c>/SUPPRESSMSGBOXES</c> keep every window away, and <c>/NORESTART</c> matters: per Inno Setup's documentation a
    /// very silent setup that wants a restart reboots without asking. <c>/DIR</c> needs a full path. TEMP points at an
    /// admin-only folder next to the package (see <see cref="InstallerProcess.RunAsync"/>) for packages that unpack their
    /// setup program into TEMP before running it with our rights. (Seen in a VM on five packages from 2021 to 2026: none
    /// installed a driver, service, task, Run or Uninstall entry; current ones ran elevated unpack their setup program
    /// into <c>C:\Windows\TempInst\is-*.tmp</c> instead, which only administrators can write to.)
    /// </para>
    /// <para>
    /// WHY not cancellable: unpacking takes seconds; Stop is honoured right after it. At the timeout the unpacker is
    /// killed (it writes only into our work folder).
    /// </para>
    /// </summary>
    /// <exception cref="PackageVerificationException">The package didn't unpack (exit code, timeout) or left something we don't accept.</exception>
    private static IReadOnlyList<string> UnpackLenovo(string installerPath, string packageDirectory, CancellationToken ct)
    {
        string name = Path.GetFileName(installerPath);
        string root = Path.GetFullPath(packageDirectory);
        if (Directory.EnumerateFileSystemEntries(root).Any())
        {
            throw new PackageVerificationException($"Extraction folder is not empty: {root}");
        }

        string temp = WorkFolderFor(root);
        var run = InstallerProcess.RunUnpacker(
            Path.GetFullPath(installerPath),
            ["/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", $"/DIR={root}", "/EXTRACT=YES"],
            temp,
            _unpackTimeout);
        if (run.TimedOut)
        {
            throw new PackageVerificationException($"{name} was still unpacking after {_unpackTimeout.TotalMinutes:0} minutes and was stopped.");
        }

        if (run.ExitCode != 0)
        {
            throw new PackageVerificationException($"{name} failed to unpack (exit code {run.ExitCode}).");
        }

        ct.ThrowIfCancellationRequested();
        return UnpackedFolder.List(root, name);
    }
}
