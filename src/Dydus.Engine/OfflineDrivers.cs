using System.Globalization;
using System.Security.Cryptography;
using Dydus.Core;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Offline;
using Dydus.Sources;
using Dydus.Sources.Download;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>A package is being copied from the offline folder into the admin-only work folder.</summary>
public sealed record CopyStarted(int Index, int Count, Device Device) : UpdateEvent;

/// <summary>The package's files are in the work folder and match the folder's manifest.</summary>
public sealed record CopyFinished(int Index, long Bytes) : UpdateEvent;

/// <summary>A verified package was written into the offline folder.</summary>
public sealed record PackageSaved(int Index, OfflinePackage Package, long Bytes) : UpdateEvent;

/// <summary>A planned package was not written into the offline folder; <see cref="OfflineSaveEntry"/> says why.</summary>
public sealed record PackageNotSaved(int Index, OfflineSaveEntry Entry) : UpdateEvent;

public enum OfflineSaveResult
{
    Saved,

    /// <summary>The folder already holds this package from an earlier download.</summary>
    AlreadyInFolder,

    /// <summary>The package itself says it is no update for the device (the INF decides, not the source's list).</summary>
    NotAnUpdate,

    Failed,

    Cancelled,
}

public sealed record OfflineSaveEntry(DeviceUpdateCheck Item, OfflineSaveResult Result, string? Message, OfflinePackage? Package);

/// <param name="Entries">One per planned item, in plan order.</param>
public sealed record OfflineDownloadOutcome(IReadOnlyList<OfflineSaveEntry> Entries, bool Cancelled);

/// <summary>
/// The offline folder's packages ranked against this PC's devices, ready for <see cref="UpdatePlanner.Plan"/> and
/// <see cref="Updater.RunAsync(IReadOnlyList{DeviceUpdateCheck}, OfflineCheck, TargetPlatform, HistoryFile, UpdateOptions, IProgress{UpdateEvent}?, Action{string}?, CancellationToken)"/>.
/// </summary>
/// <param name="Packages">Which package each candidate of <paramref name="Run"/> comes from (by reference).</param>
public sealed record OfflineCheck(string Folder, OfflineManifest Manifest, CheckRun Run, IReadOnlyDictionary<DriverCandidate, OfflinePackage> Packages);

/// <summary>
/// Drivers for a PC without internet, carried on a USB stick in three steps: <see cref="SaveList"/> on that PC,
/// <see cref="DownloadAsync"/> on a PC with internet (after a check of the list with
/// <see cref="UpdateChecker.CheckAsync"/>), then <see cref="Check"/> and the install on the first PC again.
/// <para>
/// WHY every write to the folder runs as the logged-on user (<see cref="ShellUser.RunForChosenFile(Action)"/>): the
/// user picked the folder, it may be anywhere, and an elevated process writing or deleting there would follow any link
/// someone planted. Reads run with the process's own rights and everything read is verified before it is used.
/// </para>
/// </summary>
public static class OfflineDrivers
{
    /// <summary>The <see cref="OfflineFolder.ReadmeFile"/> text in English (the CLI's; the app passes its own language).</summary>
    public const string EnglishReadme =
        """
        DYDUŚ drivers for a PC without internet
        =======================================

        This folder was made by DYDUŚ, a free, open-source driver updater (https://github.com/xNexon501/dydus).

        What is in it:
        - devices.json: the device list of the PC without internet. It holds hardware IDs, driver versions, the
          Windows version and the PC's maker and model. Serial numbers, network (MAC) addresses and names people
          gave their devices (Bluetooth headphones, printers) are removed. Nothing in this folder is sent anywhere.
        - packages and manifest.json: the drivers downloaded for that list, from official sources only (the PC
          maker's catalog and the Microsoft Update Catalog), with their SHA-256 hashes.

        How to use it:
        1. On the PC without internet: DYDUŚ > Tools > PC without internet > Save device list.
        2. On a PC with internet: DYDUŚ > Tools > Download drivers, then choose this folder.
        3. Back on the PC without internet: DYDUŚ > Tools > Install from folder.
        Every package is checked again (signature, and that it fits the device) before it is installed.
        You can delete this folder when you no longer need it.

        """;

    private const string ManifestTemp = OfflineFolder.ManifestFile + ".tmp";

    /// <summary>
    /// The offline folder for a folder the user picked: the picked one when it already is one (the user opened
    /// <c>DYDUS-offline</c> itself), otherwise <c>DYDUS-offline</c> inside it.
    /// </summary>
    public static string Resolve(string picked)
    {
        ArgumentException.ThrowIfNullOrEmpty(picked);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        return string.Equals(Path.GetFileName(full), OfflineFolder.Name, StringComparison.OrdinalIgnoreCase)
            ? full
            : Path.Combine(full, OfflineFolder.Name);
    }

    /// <summary>Whether <paramref name="folder"/> holds a saved device list.</summary>
    public static bool HasList(string folder) => File.Exists(Path.Combine(folder, OfflineFolder.ListFile));

    /// <summary>
    /// Scans this PC and saves its anonymized device list with a README into <paramref name="folder"/> (created when
    /// missing). An earlier list's packages and manifest are deleted: they were chosen for that list.
    /// </summary>
    /// <param name="readme">The README text, in the user's language.</param>
    /// <exception cref="IOException">The folder can't be written (full, read-only, removed).</exception>
    /// <exception cref="UnauthorizedAccessException">The user may not write there.</exception>
    public static HardwareDump SaveList(string folder, string readme)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(readme);

        // WHY anonymized: the list travels on a stick and may end up on someone else's PC; the sources need only
        // hardware IDs and the PC model, and the install matches by hardware ID on the PC as it is then.
        var list = DumpAnonymizer.Anonymize(UpdateChecker.TakeDump());
        string json = DumpSerializer.Serialize(list);
        ShellUser.RunForChosenFile(() =>
        {
            Directory.CreateDirectory(folder);
            File.Delete(Path.Combine(folder, ManifestTemp));
            File.Delete(Path.Combine(folder, OfflineFolder.ManifestFile));
            string packages = Path.Combine(folder, OfflineFolder.PackagesFolder);
            if (Directory.Exists(packages))
            {
                // A link inside is removed as a link, its target stays (and the user's own rights apply anyway).
                Directory.Delete(packages, recursive: true);
            }

            File.WriteAllText(Path.Combine(folder, OfflineFolder.ListFile), json);
            File.WriteAllText(Path.Combine(folder, OfflineFolder.ReadmeFile), readme.ReplaceLineEndings("\r\n"));
        });
        return list;
    }

    /// <summary>The device list saved in <paramref name="folder"/>.</summary>
    /// <exception cref="FileNotFoundException">No list was saved there.</exception>
    /// <exception cref="InvalidDataException">The file is not a device list this version can read.</exception>
    public static HardwareDump ReadList(string folder)
    {
        try
        {
            return DumpSerializer.ReadFile(Path.Combine(folder, OfflineFolder.ListFile));
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidDataException($"The device list can't be read: {ex.Message}", ex);
        }
    }

    /// <summary>The folder's manifest, or null when nothing was downloaded into it yet.</summary>
    /// <exception cref="InvalidDataException">The manifest is not one this version can use.</exception>
    public static OfflineManifest? ReadManifest(string folder)
    {
        string path = Path.Combine(folder, OfflineFolder.ManifestFile);
        return File.Exists(path) ? OfflineManifestSerializer.ReadFile(path) : null;
    }

    /// <summary>
    /// Downloads the planned packages (a plan from a check of <paramref name="list"/>), verifies each one for its
    /// device as the list describes it, and writes it with the manifest into <paramref name="folder"/>. Packages the
    /// folder already holds are kept and not downloaded again. Nothing is installed on this PC. Needs an elevated
    /// process (the admin-only work folder).
    /// </summary>
    public static async Task<OfflineDownloadOutcome> DownloadAsync(
        string folder,
        HardwareDump list,
        IReadOnlyList<DeviceUpdateCheck> plan,
        TargetPlatform platform,
        int maxParallelDownloads,
        IProgress<UpdateEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(platform);
        // WHY the folder's own list is read again: the stick may have been swapped since the check, and drivers for
        // one PC must not be written next to another PC's list.
        if (ReadList(folder).CreatedUtc != list.CreatedUtc)
        {
            throw new InvalidDataException("The device list in the folder changed since the check. Check the folder again.");
        }

        var manifest = ReadManifest(folder);
        if (manifest is not null && manifest.ListCreatedUtc != list.CreatedUtc)
        {
            throw new InvalidDataException("The folder holds drivers for another device list. Save the list on the PC without internet again.");
        }

        var packages = manifest?.Packages.ToList() ?? [];
        var entries = new OfflineSaveEntry?[plan.Count];
        var todo = new List<int>();
        for (int i = 0; i < plan.Count; i++)
        {
            if (packages.FirstOrDefault(p => SamePackage(p.Candidate, plan[i].Best!.Candidate)) is { } kept)
            {
                entries[i] = new OfflineSaveEntry(plan[i], OfflineSaveResult.AlreadyInFolder, null, kept);
                progress?.Report(new PackageNotSaved(i, entries[i]!));
            }
            else
            {
                todo.Add(i);
            }
        }

        var run = SecureDirectory.CreateUnique("work");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var catalog = new MicrosoftUpdateCatalogSource(ResponseCache.Default("microsoft-catalog"), CatalogQuota.Default(), log, (wait, token) =>
        {
            progress?.Report(new CatalogQuotaWait(Updater.CurrentCatalogItem, wait));
            return Task.Delay(wait, token);
        });
        using var downloader = new PackageDownloader(MicrosoftUpdateCatalogSource.DownloadHosts);
        var oemDownloaders = todo.Select(i => plan[i].Best!.Candidate).Where(c => c.Download is not null).Select(c => c.Source).Distinct()
            .ToDictionary(s => s, s => new PackageDownloader(OemCatalogs.Hosts(s)));
        DownloadRun<Updater.Fetched>? downloads = null;
        bool cancelled = false;
        try
        {
            var items = todo.Select(i => plan[i]).ToList();
            downloads = ParallelDownloads.Start(
                items,
                Math.Max(1, maxParallelDownloads),
                (item, n, token) => Updater.LookupAsync(catalog, item, todo[n], platform, token),
                (item, n, found, token) => Updater.DownloadAsync(
                    catalog, found.Offer.Candidate.Download is null ? downloader : oemDownloaders[found.Offer.Candidate.Source], item, todo[n], plan.Count, found, run.FullName, progress, token),
                stop.Token);
            for (int n = 0; n < todo.Count; n++)
            {
                int index = todo[n];
                var item = plan[index];
                OfflineSaveEntry entry;
                if (cancelled)
                {
                    entry = new OfflineSaveEntry(item, OfflineSaveResult.Cancelled, Updater.CancelledReason, null);
                }
                else
                {
                    try
                    {
                        var fetched = await downloads.Items[n].WaitAsync(ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();

                        // WHY again here: two devices of the same model get the same package, and the first one may
                        // have been saved by this run.
                        entry = packages.FirstOrDefault(p => SamePackage(p.Candidate, item.Best!.Candidate)) is { } same
                            ? new OfflineSaveEntry(item, OfflineSaveResult.AlreadyInFolder, null, same)
                            : SaveOne(folder, list, packages, index, item, fetched, platform, progress, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        cancelled = true;
                        entry = new OfflineSaveEntry(item, OfflineSaveResult.Cancelled, Updater.CancelledReason, null);
                    }
                    catch (Exception ex)
                    {
                        // WHY every exception: one bad package must not lose the ones already saved; it is reported
                        // and the rest go on.
                        entry = new OfflineSaveEntry(item, OfflineSaveResult.Failed, ex is OperationCanceledException ? "the download timed out" : ex.Message, null);
                    }
                }

                entries[index] = entry;
                if (entry.Result != OfflineSaveResult.Saved)
                {
                    progress?.Report(new PackageNotSaved(index, entry));
                }
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            if (downloads is not null)
            {
                await downloads.Completion.ConfigureAwait(false);
            }

            foreach (var oem in oemDownloaders.Values)
            {
                oem.Dispose();
            }

            try
            {
                Directory.Delete(run.FullName, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                progress?.Report(new WorkFolderNotDeleted(run.FullName, ex.Message));
            }
        }

        return new OfflineDownloadOutcome([.. entries.Select(e => e!)], cancelled);
    }

    /// <summary>Verifies a downloaded package for the listed device and writes it into the folder.</summary>
    private static OfflineSaveEntry SaveOne(
        string folder,
        HardwareDump list,
        List<OfflinePackage> packages,
        int index,
        DeviceUpdateCheck item,
        Updater.Fetched fetched,
        TargetPlatform platform,
        IProgress<UpdateEvent>? progress,
        CancellationToken ct)
    {
        progress?.Report(new VerifyStarted(index));
        string packageDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(fetched.Cab)!, "package")).FullName;
        OfflinePackageKind kind;
        IReadOnlyList<(string Source, string Relative)> files;
        string infName;
        if (fetched.Offer.Candidate.Download is null)
        {
            // WHY verified here too, although the PC without internet verifies again: a package that doesn't fit the
            // listed device is found out now, while the user can still download another one, and its signature is
            // checked here with revocation.
            var verified = PackageVerifier.Verify(fetched.Cab, packageDir, item.Device, fetched.Offer, platform, ExpectedSigner.MicrosoftWhql);
            (kind, files, infName) = (OfflinePackageKind.Cab, [(fetched.Cab, Path.GetFileName(fetched.Cab))], Path.GetFileName(verified.InfPath));
        }
        else
        {
            var verified = OemPackage.Prepare(fetched.Cab, packageDir, item.Device, fetched.Offer, platform, ct, out string? notAnUpdate);
            if (verified is null)
            {
                return new OfflineSaveEntry(item, OfflineSaveResult.NotAnUpdate, notAnUpdate, null);
            }

            (kind, files, infName) = (OfflinePackageKind.Folder, UnpackedFiles(packageDir), Path.GetFileName(verified.InfPath));
        }

        progress?.Report(new PackageVerified(index, infName, ExpectedSigner.MicrosoftWhql.CommonName));
        var saved = WritePackage(folder, packages, kind, files, item, ct);
        try
        {
            WriteManifest(folder, list, [.. packages, saved]);
        }
        catch
        {
            // WHY removed: a package the manifest doesn't list is never installed, and a later run would not know it.
            TryDelete(OfflinePath(folder, saved.Folder));
            throw;
        }

        // WHY only now: a package counts as in the folder once the manifest lists it.
        packages.Add(saved);
        long bytes = saved.Files.Sum(f => f.Bytes);
        progress?.Report(new PackageSaved(index, saved, bytes));
        return new OfflineSaveEntry(item, OfflineSaveResult.Saved, null, saved);
    }

    /// <summary>Every file of an unpacked package, with its path relative to the package's folder.</summary>
    /// <exception cref="PackageVerificationException">A name can't be kept in the offline folder.</exception>
    private static List<(string Source, string Relative)> UnpackedFiles(string packageDir)
    {
        // WHY no links: the folder was filled by unpacking a package, and a link there would copy something else.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var files = new List<(string, string)>();
        foreach (string file in Directory.EnumerateFiles(packageDir, "*", options))
        {
            string relative = Path.GetRelativePath(packageDir, file).Replace('\\', '/');
            if (!OfflineManifestSerializer.IsSafeRelativePath(relative))
            {
                throw new PackageVerificationException($"The package holds a file name DYDUŚ can't keep in the folder: {relative}");
            }

            files.Add((file, relative));
        }

        if (files.Count > OfflineManifestSerializer.MaxFilesPerPackage)
        {
            throw new PackageVerificationException($"The package has {files.Count} files, more than the {OfflineManifestSerializer.MaxFilesPerPackage} the folder may hold.");
        }

        return files;
    }

    /// <summary>
    /// Copies a package's files into a new <c>packages\&lt;n&gt;</c> folder, hashing each as it goes. A copy that
    /// fails halfway is removed again.
    /// </summary>
    internal static OfflinePackage WritePackage(
        string folder,
        List<OfflinePackage> packages,
        OfflinePackageKind kind,
        IReadOnlyList<(string Source, string Relative)> files,
        DeviceUpdateCheck item,
        CancellationToken ct)
    {
        if (packages.Count >= OfflineManifestSerializer.MaxPackages)
        {
            throw new PackageVerificationException($"The folder already holds {packages.Count} packages, the most it may hold.");
        }

        long needed = files.Sum(f => new FileInfo(f.Source).Length);
        RequireFreeSpace(folder, needed);
        int number = packages.Select(p => PackageNumber(p.Folder)).DefaultIfEmpty(0).Max() + 1;
        string relativeFolder;
        while (true)
        {
            relativeFolder = $"{OfflineFolder.PackagesFolder}/{number.ToString(CultureInfo.InvariantCulture)}";
            if (!ShellUser.RunForChosenFile(() => Directory.Exists(OfflinePath(folder, relativeFolder))))
            {
                break;
            }

            // A leftover of an earlier run that stopped before its manifest was written.
            number++;
        }

        // WHY checked before anything is written: the reader refuses the whole manifest for one such name, which
        // would cost the user every package already in the folder.
        if (files.FirstOrDefault(f => !OfflineManifestSerializer.IsSafePackageFile(relativeFolder, f.Relative)) is { Relative: { } bad })
        {
            throw new PackageVerificationException($"The package holds a file name DYDUŚ can't keep in the folder: {bad}");
        }

        string target = OfflinePath(folder, relativeFolder);
        var written = new List<OfflineFile>(files.Count);
        try
        {
            ShellUser.RunForChosenFile(() => Directory.CreateDirectory(target));
            foreach (var (source, relative) in files)
            {
                ct.ThrowIfCancellationRequested();
                string destination = OfflinePath(target, relative);
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var output = ShellUser.RunForChosenFile(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    return new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                });
                var (hash, bytes) = CopyHashing(input, output, long.MaxValue, ct);
                written.Add(new OfflineFile(relative, hash, bytes));
            }
        }
        catch
        {
            TryDelete(target);
            throw;
        }

        return new OfflinePackage
        {
            Kind = kind,
            Folder = relativeFolder,
            Files = written,
            DeviceName = item.Device.DisplayName,
            NetworkAdapter = NetworkAdapters.IsNetworkAdapter(item.Device),
            Candidate = OfflineCandidate.From(item.Best!.Candidate),
        };
    }

    private static int PackageNumber(string relativeFolder) =>
        int.TryParse(relativeFolder.AsSpan(relativeFolder.LastIndexOf('/') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int n) ? n : 0;

    /// <summary>WHY written to a temporary file first: a stick pulled out halfway must not leave a cut manifest.</summary>
    internal static void WriteManifest(string folder, HardwareDump list, List<OfflinePackage> packages)
    {
        var manifest = new OfflineManifest
        {
            CreatedUtc = DateTimeOffset.UtcNow,
            ToolVersion = ProductInfo.Version,
            ListCreatedUtc = list.CreatedUtc,
            Packages = [.. packages],
        };
        OfflineManifestSerializer.Validate(manifest);
        string json = OfflineManifestSerializer.Serialize(manifest);
        ShellUser.RunForChosenFile(() =>
        {
            string temp = Path.Combine(folder, ManifestTemp);
            File.WriteAllText(temp, json);
            File.Move(temp, Path.Combine(folder, OfflineFolder.ManifestFile), overwrite: true);
        });
    }

    /// <exception cref="IOException">Clearly not enough free space.</exception>
    private static void RequireFreeSpace(string folder, long needed)
    {
        long free;
        try
        {
            free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // A network share or a drive Windows can't describe: the copy itself will tell.
            return;
        }

        if (free < needed)
        {
            throw new IOException(string.Create(CultureInfo.InvariantCulture,
                $"not enough free space on the drive: the package needs {needed / (1024 * 1024) + 1} MB, {free / (1024 * 1024)} MB are free"));
        }
    }

    /// <summary>
    /// The folder's packages ranked against <paramref name="present"/> (this PC's devices now). Devices no package
    /// names come back as <see cref="UpdateStatus.NotFound"/>.
    /// </summary>
    /// <exception cref="InvalidDataException">The folder holds no downloaded drivers, or its manifest is not usable.</exception>
    public static OfflineCheck Check(string folder, IReadOnlyList<Device> present, TargetPlatform platform)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(present);
        ArgumentNullException.ThrowIfNull(platform);
        var manifest = ReadManifest(folder);
        if (manifest is null || manifest.Packages.Count == 0)
        {
            throw new InvalidDataException("The folder holds no downloaded drivers yet.");
        }

        var packages = new Dictionary<DriverCandidate, OfflinePackage>(ReferenceEqualityComparer.Instance);
        foreach (var package in manifest.Packages)
        {
            packages[package.Candidate.ToCandidate()] = package;
        }

        var (devices, gpus, components) = UpdateChecker.Checkable(present);
        var candidates = packages.Keys.ToList();
        var results = devices
            .Select(d => new DeviceResult(d, DriverRanker.Check(d, platform, candidates), null, false))
            .ToArray();
        return new OfflineCheck(folder, manifest, new CheckRun(results, [], false, gpus, components), packages);
    }

    /// <summary>
    /// Copies a planned package from the offline folder into the run's admin-only work folder. Each file must have
    /// the size and SHA-256 the manifest lists. WHY copied first: the stick could be changed or pulled out while the
    /// package is verified and installed; the copy can't.
    /// </summary>
    internal static Task<Updater.Fetched> CopyToWorkAsync(
        OfflineCheck offline,
        DeviceUpdateCheck item,
        int index,
        int count,
        DriverOffer offer,
        string source,
        string runDir,
        IProgress<UpdateEvent>? progress,
        CancellationToken ct) => Task.Run(
        () =>
        {
            var package = offline.Packages[offer.Candidate];
            progress?.Report(new CopyStarted(index, count, item.Device));
            string dir = Directory.CreateDirectory(Path.Combine(runDir, (index + 1).ToString(CultureInfo.InvariantCulture))).FullName;
            string copy = Directory.CreateDirectory(Path.Combine(dir, "copy")).FullName;
            long total = 0;
            foreach (var file in package.Files)
            {
                ct.ThrowIfCancellationRequested();
                string from = OfflinePath(OfflinePath(offline.Folder, package.Folder), file.Path);
                string to = OfflinePath(copy, file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    // WHY a limit of the listed size + 1: a bigger file is wrong anyway, and copying stops there.
                    var (hash, bytes) = CopyHashing(input, output, file.Bytes + 1, ct);
                    if (bytes != file.Bytes || hash != file.Sha256)
                    {
                        throw new PackageVerificationException($"{package.Folder}/{file.Path} on the stick is not the file that was downloaded (size or SHA-256 differs); download it again");
                    }
                }

                total += file.Bytes;
            }

            progress?.Report(new CopyFinished(index, total));

            // A CAB is the file itself; an unpacked package is its folder.
            string path = package.Kind == OfflinePackageKind.Cab ? OfflinePath(copy, package.Files[0].Path) : copy;
            return new Updater.Fetched(offer, path, source);
        },
        ct);

    /// <summary>The verified package of a copied offline package for the device as it is now; see <see cref="Updater"/>.</summary>
    internal static VerifiedPackage? Prepare(OfflineCheck offline, Updater.Fetched fetched, Device device, TargetPlatform platform, CancellationToken ct, out string? notAnUpdate)
    {
        notAnUpdate = null;
        var package = offline.Packages[fetched.Offer.Candidate];

        // WHY accepting an unreachable revocation server: this PC has no internet, which is the point of the folder.
        // The PC that downloaded the package checked its signature with revocation; a certificate known to be revoked
        // still fails here.
        if (package.Kind == OfflinePackageKind.Cab)
        {
            string packageDir = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(fetched.Cab)!)!, "package")).FullName;
            return PackageVerifier.Verify(fetched.Cab, packageDir, device, fetched.Offer, platform, ExpectedSigner.MicrosoftWhql, acceptRevocationOffline: true);
        }

        var files = package.Files.Select(f => f.Path.Replace('/', '\\')).ToList();
        var infs = PackageVerifier.ReadInfs(fetched.Cab, files, platform, out var unreadable, OemPackage.MaxInfs);
        return OemPackage.Choose(fetched.Cab, files, infs, unreadable, device, fetched.Offer, platform, ct, out notAnUpdate, acceptRevocationOffline: true);
    }

    /// <summary>The same package of the same source, whatever the device it was downloaded for.</summary>
    /// <summary>Whether <paramref name="manifest"/> already holds the package of <paramref name="candidate"/>.</summary>
    public static bool HasPackage(OfflineManifest manifest, DriverCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(candidate);
        return manifest.Packages.Any(p => SamePackage(p.Candidate, candidate));
    }

    private static bool SamePackage(OfflineCandidate saved, DriverCandidate wanted) =>
        saved.Source == wanted.Source && saved.Id == wanted.Id && saved.Version == wanted.Version.ToString();

    /// <summary>A validated '/'-separated relative path under <paramref name="root"/>.</summary>
    private static string OfflinePath(string root, string relative) =>
        Path.Combine([root, .. relative.Split('/')]);

    private static (string Sha256, long Bytes) CopyHashing(Stream input, Stream output, long limit, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1024 * 1024];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > limit)
            {
                break;
            }

            sha.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
        }

        return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
    }

    private static void TryDelete(string target)
    {
        try
        {
            ShellUser.RunForChosenFile(() =>
            {
                if (Directory.Exists(target))
                {
                    Directory.Delete(target, recursive: true);
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left behind; the next download skips the folder number and a new list deletes it.
        }
    }
}
