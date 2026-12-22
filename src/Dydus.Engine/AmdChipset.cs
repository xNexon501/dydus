using System.Diagnostics;
using System.Text;
using Dydus.Core;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources;
using Dydus.Sources.Chipset;
using Dydus.Sources.Download;
using Dydus.Sources.Gpu;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>AMD's chipset page is being read.</summary>
public sealed record AmdChipsetStarted : CheckEvent;

/// <summary>A new revision of AMD's chipset package is being downloaded (once per revision).</summary>
public sealed record AmdChipsetDownloadProgressed(DownloadProgress Progress) : CheckEvent;

/// <summary>The downloaded package is verified and unpacked (about a minute).</summary>
public sealed record AmdChipsetUnpacking : CheckEvent;

/// <param name="Offers">Devices the package has an update for.</param>
public sealed record AmdChipsetFinished(Version Revision, int Offers) : CheckEvent;

public sealed record AmdChipsetFailed(string Message) : CheckEvent;

/// <summary>An unpacked revision of AMD's chipset package: the driver folders for the running Windows only.</summary>
/// <param name="Folder">The admin-only cache folder of this revision.</param>
/// <param name="Files">Every file below <paramref name="Folder"/>, relative to it.</param>
internal sealed record AmdChipsetPackage(
    Version Revision,
    DateOnly Date,
    string Folder,
    IReadOnlyList<string> Files,
    IReadOnlyList<PackageInf> Infs,
    IReadOnlyDictionary<string, string> Unreadable)
{
    /// <summary>
    /// The offer template for the package's INFs: version, date, provider and IDs come from each INF. The ID is the
    /// revision, so the install finds the same unpacked folder and the history names the package.
    /// </summary>
    public DriverCandidate Template => AmdChipset.Template(Revision, Date);
}

/// <summary>
/// AMD's chipset package (<see cref="AmdChipsetPage"/>): one signed NSIS installer with every chipset driver for AM4 and
/// AM5 desktops. DYDUŚ never runs its setup. The inner InstallShield launcher is taken out of it and run only for an
/// MSI administrative install (which copies files and installs nothing), as LocalSystem (<see cref="SystemUnpackTask"/>
/// says why); then each INF goes in the Windows PnP way like any other driver update, only when it is an update for a
/// device and Microsoft's WHQL signature covers it.
/// <para>
/// Each revision is downloaded and unpacked once, during the first check that finds it, and the driver folders for the
/// running Windows are kept in an admin-only cache until a newer revision replaces them.
/// </para>
/// </summary>
public static class AmdChipset
{
    internal const string CacheParent = "amd-chipset";

    /// <summary>The inner launcher's file name, also its OriginalFilename in its version resource.</summary>
    private const string LauncherName = "AMD_Chipset_Drivers.exe";

    /// <summary>WHY: the package was 79 MB on 2026-12-08; AMD's other installers are far larger, so this is loose.</summary>
    private const long MaxPackageBytes = 512L << 20;

    /// <summary>Free space left after the download for the launcher (23 MB) and the unpacked files (128 MB).</summary>
    private const long ReserveBytes = 1L << 30;

    /// <summary>WHY 10 minutes: the unpack took 15-35 s in a VM.</summary>
    private static readonly TimeSpan _unpackTimeout = TimeSpan.FromMinutes(10);

    private static readonly byte[] _launcherMarker = Encoding.Unicode.GetBytes(LauncherName);

    /// <summary>
    /// Whether to check the package on this PC: a 64-bit x86 (amd64) desktop with an AMD platform device (PCI vendor 1022: the
    /// chipset, the processor's root complex). WHY desktops only: AMD lists the package only for its desktop chipsets;
    /// a laptop gets its chipset drivers from its maker. Unknown (the power report failed) counts as a laptop.
    /// </summary>
    internal static bool Applies(IReadOnlyList<Device> devices, TargetPlatform platform, bool? isLaptop) =>
        isLaptop == false
        && string.Equals(platform.Architecture, "amd64", StringComparison.OrdinalIgnoreCase)
        && devices.Any(d => d.HardwareIds.Any(id => id.StartsWith(@"PCI\VEN_1022&", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The package folder for <paramref name="platform"/>: AMD ships each driver built for Windows 11 (<c>W11x64</c>)
    /// and for Windows 10 (<c>WTx64</c>), sometimes in different versions. WHY only one: both list the same devices,
    /// so with both every device would have two INFs that are an update, and none would be offered.
    /// </summary>
    internal static string Variant(TargetPlatform platform) => platform.Build >= 22000 ? "W11x64" : "WTx64";

    /// <summary>The offer comes from AMD's chipset package (installed from the cache, not downloaded).</summary>
    internal static bool IsFrom(DriverCandidate candidate) => candidate.Source == AmdChipsetPage.SourceName;

    internal static DriverCandidate Template(Version revision, DateOnly date) => new()
    {
        Source = AmdChipsetPage.SourceName,
        Id = revision.ToString(),
        Title = $"AMD Chipset Software {revision}",
        Version = default,
        Date = date,
    };

    /// <summary>
    /// Reads AMD's page and returns the current revision unpacked, from the cache or by downloading and unpacking it.
    /// Needs an elevated process.
    /// </summary>
    /// <exception cref="SourceException">The page could not be read.</exception>
    /// <exception cref="PackageDownloadException">The download failed.</exception>
    /// <exception cref="PackageVerificationException">The package or what it unpacked to can't be used.</exception>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused the unpack task.</exception>
    internal static async Task<AmdChipsetPackage> PrepareAsync(TargetPlatform platform, IProgress<CheckEvent>? progress, Action<string>? log, CancellationToken ct)
    {
        var release = await AmdChipsetPage.FetchAsync(platform.Build >= 22000, log, ct).ConfigureAwait(false);
        log?.Invoke($"{AmdChipsetPage.SourceName}: {release.Revision} ({release.Date:yyyy-MM-dd}) on AMD's page");
        string variant = Variant(platform);
        var parent = SecureDirectory.Ensure(CacheParent);
        string name = $"{release.Revision}-{variant}";

        // WHY a lock of its own: checks don't take the run lock (the app and the CLI may check at once), and the unpack
        // task has one fixed name, so two unpacks would replace each other's task.
        using var unpackLock = TryLock(parent.FullName)
            ?? throw new PackageVerificationException($"Another {ProductInfo.Name} window is unpacking AMD's chipset package; check again in a minute.");
        if (Directory.Exists(Path.Combine(parent.FullName, name)))
        {
            try
            {
                return Load(release.Revision, release.Date, platform);
            }
            catch (Exception ex) when (ex is PackageVerificationException or UnauthorizedAccessException)
            {
                // WHY unpacked again: a damaged copy (files removed or changed since), or one the user looked into with
                // Explorer's "Continue", would otherwise fail every check until AMD publishes its next revision.
                log?.Invoke($"{AmdChipsetPage.SourceName} {release.Revision}: the unpacked copy can't be used ({ex.Message}); unpacking it again");
                Forget(release.Revision, platform, log);
            }
        }

        var work = SecureDirectory.CreateUnique("work");
        try
        {
            string installer;
            using (var downloader = new PackageDownloader(AmdChipsetPage.Hosts, maxBytes: MaxPackageBytes, reserveBytes: ReserveBytes))
            {
                // WHY signer only: AMD publishes no hash; the file is checked against AMD's signature and the revision.
                var download = new PackageDownload(release.Url, release.FileName, Sha256: null, Sha1: null)
                {
                    SignerOnly = true,
                    Referer = GpuInstallerDownload.AmdReferer,
                };
                var bytes = progress is null ? null : new Updater.InlineProgress<DownloadProgress>(p => progress.Report(new AmdChipsetDownloadProgressed(p)));
                log?.Invoke($"{AmdChipsetPage.SourceName}: downloading {release.Url}");
                installer = await downloader.DownloadAsync(download, work.FullName, ct, bytes).ConfigureAwait(false);
            }

            progress?.Report(new AmdChipsetUnpacking());
            await Task.Run(() => Unpack(installer, release, work.FullName, variant, parent.FullName, log, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                work.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Could not delete {work.FullName}: {ex.Message}");
            }
        }

        RemoveOtherRevisions(parent.FullName, name, log);
        return Load(release.Revision, release.Date, platform);
    }

    /// <summary>
    /// The unpacked revision <paramref name="revision"/> for <paramref name="platform"/> from the cache, read again (the
    /// install calls this right before it installs from it).
    /// </summary>
    /// <exception cref="PackageVerificationException">The revision is not in the cache (a newer one replaced it), or its files can't be used.</exception>
    internal static AmdChipsetPackage Load(Version revision, DateOnly date, TargetPlatform platform)
    {
        string name = $"{revision}-{Variant(platform)}";
        if (!Directory.Exists(Path.Combine(SecureDirectory.Ensure(CacheParent).FullName, name)))
        {
            throw new PackageVerificationException($"{AmdChipsetPage.SourceName} {revision} is no longer unpacked on this PC; check again.");
        }

        // WHY Ensure on the folder itself: it checks its owner and ACL again, so only a folder SYSTEM or
        // Administrators made is read.
        var folder = SecureDirectory.Ensure($"{CacheParent}\\{name}");
        var files = UnpackedFolder.List(folder.FullName, name);
        var infs = PackageVerifier.ReadInfs(folder.FullName, files, platform, out var unreadable);
        return new AmdChipsetPackage(revision, date, folder.FullName, files, infs, unreadable);
    }

    /// <summary>
    /// Deletes the unpacked revision, so the next check unpacks it again. Called when its files failed a check. Best
    /// effort.
    /// </summary>
    private static void Forget(Version revision, TargetPlatform platform, Action<string>? log)
    {
        string dir = Path.Combine(SecureDirectory.Root, CacheParent, $"{revision}-{Variant(platform)}");
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Could not delete {dir}: {ex.Message}");
        }
    }

    /// <summary>An exclusively opened lock file in the cache folder, or null while another process holds it.</summary>
    private static FileStream? TryLock(string parent)
    {
        try
        {
            return new FileStream(Path.Combine(parent, "unpack.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// What the package offers <paramref name="device"/>: the one INF that is an update for it, or null. WHY the same
    /// rule as for any maker package: when two INFs are an update (AMD's power management driver comes in one folder
    /// per processor family, all for the same IDs, and AMD's setup picks by processor), Windows would choose by its
    /// own ranking, so DYDUŚ offers none of them.
    /// </summary>
    internal static PackageChoice? Choose(AmdChipsetPackage package, Device device, TargetPlatform platform, out string? reason) =>
        PackageCheck.ChooseUpdate(package.Infs, package.Files, device, package.Template, platform, out reason, out _);

    /// <summary>How many of the package's INFs are an update for <paramref name="device"/> on their own (more than one: none is offered).</summary>
    internal static int Updates(AmdChipsetPackage package, Device device, TargetPlatform platform) =>
        package.Infs
            .Where(i => PackageCheck.CanBeTheDriver(i.Inf))
            .Select(i => i.AsCandidate(package.Template, platform))
            .Count(c => c is not null && DriverRanker.Check(device, platform, [c]).Best is not null);

    private static void Unpack(string installerPath, AmdChipsetRelease release, string work, string variant, string parent, Action<string>? log, CancellationToken ct)
    {
        // WHY held open from the signature check until the launcher is taken out of it: nothing can change it in between.
        using var installer = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        CheckSigned(installerPath, release.Revision);

        string launcherPath = Path.Combine(work, LauncherName);
        if (!NsisArchive.ExtractOne(installer, IsLauncher, launcherPath, ct))
        {
            throw new PackageVerificationException($"{release.FileName} has no {LauncherName} inside.");
        }

        // WHY held open until it ran: the task runs exactly the file that was checked.
        using var launcher = new FileStream(launcherPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        CheckSigned(launcherPath, release.Revision);
        if (FileVersionInfo.GetVersionInfo(launcherPath).OriginalFilename != LauncherName)
        {
            throw new PackageVerificationException($"{LauncherName} in {release.FileName} is not AMD's chipset setup.");
        }

        ct.ThrowIfCancellationRequested();
        string admin = Path.Combine(work, "admin");
        string msiLog = Path.Combine(work, "msi.log");
        var before = SystemProfileCopies();

        // WHY these arguments: /a is InstallShield's administrative install, which hands msiexec ACTION=ADMIN: the MSI's
        // files are copied to TARGETDIR and nothing is installed (seen in a VM: only the standard admin actions run, no
        // custom action, no change to drivers, services, programs or the registry). /s and /w: no launcher window, and
        // it waits for msiexec. Each /v passes one argument to msiexec: /qn no UI, TARGETDIR our folder, and /l*v our
        // own log. WHY our own log: the launcher adds a log in C:\AMD\..., a folder any user can create beforehand
        // (C:\ lets users create folders), so msiexec running as LocalSystem would write into a folder a user controls.
        // A later /l*v replaces it (seen in a VM: C:\AMD is never created).
        InstallerRun run;
        try
        {
            run = InstallerProcess.RunUnpackerAsLocalSystem(
                launcherPath,
                ["/a", "/s", "/w", "/v/qn", $"/vTARGETDIR={admin}", "/v/l*v", $"/v{msiLog}"],
                work,
                _unpackTimeout,
                ct);
        }
        catch (ArgumentException ex)
        {
            // The arguments may hold no space (see SystemUnpackTask.BuildXml): a ProgramData folder moved to a path
            // with one can't be used for this package.
            throw new PackageVerificationException($"{LauncherName} can't be run from {work}: {ex.Message}", ex);
        }
        finally
        {
            // WHY also after a failure: the launcher may have copied its MSI before the run went wrong.
            RemoveSystemProfileCopies(before, log);
        }

        if (run.TimedOut)
        {
            throw new PackageVerificationException($"{LauncherName} was still unpacking after {_unpackTimeout.TotalMinutes:0} minutes and was stopped.");
        }

        if (run.ExitCode != 0)
        {
            throw new PackageVerificationException($"{LauncherName} failed to unpack (exit code {run.ExitCode}).");
        }

        log?.Invoke($"{AmdChipsetPage.SourceName}: unpacked in {run.Duration.TotalSeconds:0} s");
        ct.ThrowIfCancellationRequested();
        Keep(admin, variant, Path.Combine(parent, $"{release.Revision}-{variant}"), release.FileName);
    }

    /// <summary>
    /// Moves the <paramref name="variant"/> folders of the unpacked package (<c>Chipset_Software\&lt;driver&gt;\&lt;variant&gt;</c>)
    /// into <paramref name="target"/>, keeping their relative paths. WHY by moving a whole staging folder at the end: a
    /// cache folder that exists is always complete, so a run that stopped halfway is never read as a revision.
    /// </summary>
    private static void Keep(string admin, string variant, string target, string packageName)
    {
        var folders = VariantFolders(UnpackedFolder.List(admin, packageName), variant);
        if (folders.Count == 0)
        {
            throw new PackageVerificationException($"{packageName} unpacked no driver folder for {variant}.");
        }

        string staging = Path.Combine(Path.GetDirectoryName(target)!, "staging-" + Guid.NewGuid().ToString("N")[..8]);
        foreach (string folder in folders)
        {
            string to = Path.Combine(staging, folder);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            Directory.Move(Path.Combine(admin, folder), to);
        }

        Directory.Move(staging, target);
    }

    /// <summary>
    /// The driver folders for <paramref name="variant"/> among the unpacked <paramref name="files"/> (relative paths):
    /// <c>Chipset_Software\&lt;driver&gt;\&lt;variant&gt;</c> for every driver that has files there. Everything else (the
    /// MSIs, the other Windows's folders) is not kept.
    /// </summary>
    internal static IReadOnlyList<string> VariantFolders(IEnumerable<string> files, string variant) =>
        [.. files
            .Select(f => f.Split('\\', '/'))
            .Where(p => p.Length >= 4
                && p[0].Equals("Chipset_Software", StringComparison.OrdinalIgnoreCase)
                && p[2].Equals(variant, StringComparison.OrdinalIgnoreCase))
            .Select(p => string.Join('\\', p[..3]))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)];

    private static void CheckSigned(string path, Version revision)
    {
        string name = Path.GetFileName(path);
        var check = SignatureVerifier.VerifyFile(path);
        if (!check.IsTrusted)
        {
            throw new PackageVerificationException($"{name}: {check.Describe()}");
        }

        if (ExpectedSigner.Amd.Mismatch(check.Chain) is { } mismatch)
        {
            throw new PackageVerificationException($"{name}: {mismatch}");
        }

        // WHY the version too: an older package is validly signed as well. The page's revision, the outer installer and
        // the setup inside must all be the same release.
        string? version = FileVersionInfo.GetVersionInfo(path).FileVersion?.Trim();
        if (!Version.TryParse(version, out var fileVersion) || fileVersion != revision)
        {
            throw new PackageVerificationException($"{name} is version {version ?? "unknown"}, not {revision} as AMD's page says.");
        }
    }

    /// <summary>
    /// The launcher: a Windows executable that names itself AMD_Chipset_Drivers.exe in its version resource (UTF-16).
    /// Signature and version are checked once it is written out.
    /// </summary>
    private static bool IsLauncher(ReadOnlySpan<byte> file) => file.StartsWith("MZ"u8) && file.IndexOf(_launcherMarker) >= 0;

    /// <summary>
    /// Where the launcher copies its MSI when it runs as LocalSystem: the 32-bit system profile (the launcher is a
    /// 32-bit program), <c>AppData\Roaming\AMD\Chipset_Software\{GUID}</c>. It leaves the copy (24 MB) there.
    /// </summary>
    private static string SystemProfileCopyParent =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "config", "systemprofile", "AppData", "Roaming", "AMD", "Chipset_Software");

    private static HashSet<string> SystemProfileCopies() =>
        Directory.Exists(SystemProfileCopyParent)
            ? new HashSet<string>(Directory.EnumerateDirectories(SystemProfileCopyParent), StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Deletes the MSI copies this run left in LocalSystem's profile. WHY only new folders: one that was there before
    /// may belong to an AMD install someone else ran as LocalSystem (e.g. a company's software deployment).
    /// </summary>
    private static void RemoveSystemProfileCopies(HashSet<string> before, Action<string>? log)
    {
        foreach (string dir in SystemProfileCopies().Where(d => !before.Contains(d)))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Could not delete {dir}: {ex.Message}");
            }
        }
    }

    /// <summary>Deletes older revisions and leftovers of runs that stopped halfway. Best effort.</summary>
    private static void RemoveOtherRevisions(string parent, string keep, Action<string>? log)
    {
        foreach (string dir in Directory.EnumerateDirectories(parent).Where(d => !string.Equals(Path.GetFileName(d), keep, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Could not delete {dir}: {ex.Message}");
            }
        }
    }
}
