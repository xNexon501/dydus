using System.ComponentModel;
using System.Globalization;
using Dydus.Core;
using Dydus.Core.Backup;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Offline;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>A driver and its add-ons are being read from the driver store and their signatures checked.</summary>
public sealed record BackupChecking(int Index, int Count, BackupItem Item) : UpdateEvent;

/// <summary>A checked driver is being copied into the backup folder.</summary>
public sealed record BackupCopying(int Index, int Count, BackupItem Item) : UpdateEvent;

/// <summary>Everything is written; the drivers in the backup are read back from the drive one by one.</summary>
public sealed record BackupReadingBack(int Index, int Count, BackupItem Item) : UpdateEvent;

/// <summary>A driver is in the backup folder, or will not be; <paramref name="Entry"/> says which.</summary>
public sealed record BackupEntryDone(int Index, BackupSaveEntry Entry) : UpdateEvent;

/// <param name="Unread">Packages of the driver store that could not be read, so nothing is known about them.</param>
public sealed record BackupList(BackupChoice Choice, IReadOnlyList<UnreadPackage> Unread);

/// <summary>An add-on left out of the backup, although its driver was saved.</summary>
public sealed record BackupAddonProblem(StorePackage Package, string Reason);

/// <param name="Saved">The package as the manifest lists it, or null when it was not saved.</param>
/// <param name="Message">Why it was not saved.</param>
public sealed record BackupSaveEntry(BackupItem Item, BackupPackage? Saved, string? Message, IReadOnlyList<BackupAddonProblem> AddonProblems)
{
    /// <summary>Bytes in the backup folder, add-ons included.</summary>
    public long Bytes => Saved is null ? 0 : Saved.Files.Sum(f => f.Bytes) + Saved.Addons.Sum(a => a.Files.Sum(f => f.Bytes));
}

/// <param name="Folder">The new backup folder, or null when nothing was saved.</param>
/// <param name="Entries">One per chosen driver, in the order given; empty when cancelled.</param>
public sealed record BackupSaveOutcome(string? Folder, IReadOnlyList<BackupSaveEntry> Entries, bool Cancelled)
{
    /// <summary>
    /// The folders of the network drivers, for Windows' setup when it finds no network: the first one with its whole path, the
    /// others by name; null without any. WHY not only the first: a laptop has a wired and a wireless adapter, and only the user knows
    /// which one is needed.
    /// </summary>
    public string? NetworkFolder => Folder is not null
        && Entries.Select(e => e.Saved).OfType<BackupPackage>().Where(s => s.NetworkAdapter).Select(s => s.Folder).OrderBy(PackageFolderName.NumberOf).ToList() is [var first, .. var others]
            ? string.Join(", ", others.Select(o => o[(o.LastIndexOf('/') + 1)..]).Prepend(PackageFolder.PathIn(Folder, first)))
            : null;
}

/// <summary>A package of a backup that can't be used, and why (its INF is missing or damaged).</summary>
public sealed record UnusableBackupPackage(BackupPackage Package, string Reason);

/// <summary>An add-on of a backup that can't be used, and why.</summary>
public sealed record UnusableBackupAddon(BackupAddon Addon, string Reason);

/// <summary>What to install on a device that only lacks add-ons of its driver.</summary>
/// <param name="Extensions">The missing extension INFs, in the order of <see cref="DeviceUpdateCheck.MissingAddons"/>.</param>
/// <param name="Components">
/// Drivers of software components saved with the same drivers. WHY with them: an extension INF can create the
/// components, and Windows then looks for their drivers in the driver store.
/// </param>
public sealed record AddonRestore(IReadOnlyList<(DriverOffer Offer, BackupAddon Addon)> Extensions, IReadOnlyList<BackupAddon> Components);

/// <summary>
/// A backup's drivers ranked against this PC's devices, ready for <see cref="UpdatePlanner.Plan"/> and
/// <see cref="Updater.RunAsync(IReadOnlyList{DeviceUpdateCheck}, BackupCheck, TargetPlatform, HistoryFile, UpdateOptions, IProgress{UpdateEvent}?, Action{string}?, CancellationToken)"/>.
/// </summary>
/// <param name="Packages">Which package each candidate of <paramref name="Run"/> comes from (by reference).</param>
public sealed record BackupCheck(
    string Folder,
    BackupManifest Manifest,
    CheckRun Run,
    IReadOnlyDictionary<DriverCandidate, BackupPackage> Packages,
    IReadOnlyList<UnusableBackupPackage> Unusable)
{
    /// <summary>The add-ons to install, by the <see cref="DeviceUpdateCheck.Best"/> candidate of the devices that only lack those (by reference).</summary>
    public IReadOnlyDictionary<DriverCandidate, AddonRestore> AddonRestores { get; init; } =
        new Dictionary<DriverCandidate, AddonRestore>(ReferenceEqualityComparer.Instance);

    public IReadOnlyList<UnusableBackupAddon> UnusableAddons { get; init; } = [];
}

/// <summary>
/// A backup of the PC's own drivers for a Windows reinstall: <see cref="Find"/> and <see cref="SaveAsync"/> before it,
/// <see cref="FindFolders"/>, <see cref="Check"/> and the install after it. Nothing is downloaded at any point.
/// Only packages covered by Microsoft's WHQL signature are saved and restored, as everywhere in DYDUŚ.
/// </summary>
public static class ReinstallBackup
{
    /// <summary>The source a restored driver has in the plan and the history.</summary>
    public const string SourceName = "Driver backup";

    /// <summary>The <see cref="BackupFolder.ReadmeFile"/> text in English (the CLI's; the app passes its own language).</summary>
    public const string EnglishReadme =
        """
        DYDUŚ driver backup
        ===================

        This folder was made by DYDUŚ, a free, open-source driver updater (https://github.com/xNexon501/dydus).

        What is in it:
        - packages: the drivers this PC's devices used, copied from Windows as they were.
        - manifest.json: the list of those drivers with their SHA-256 hashes, and the PC's maker and model.
        Graphics card drivers and printer drivers are not in it: install fresh ones from their makers.

        How to use it:
        1. Keep this folder on a USB stick or another drive. Reinstalling Windows can erase the system drive.
        2. If Windows setup finds no network: choose "Install driver" there and open the "Network" folder in packages.
        3. After the reinstall: DYDUŚ > Tools > Driver backup > Restore, then choose this folder.
        Every driver is checked again (signature, and that it fits the device) before it is installed. A driver Windows
        already has in a newer version is left as it is.

        """;

    private const string Mismatch = "in the backup is not the file that was saved (size or SHA-256 differs)";

    /// <summary>WHY a limit: a folder with more backups than this is not one a person made.</summary>
    private const int MaxAttempts = 1000;

    /// <summary>The longest name a package's folder needs; <see cref="PackageFolderName"/> adds words only where there is room.</summary>
    private static readonly string _longestFolder = string.Create(CultureInfo.InvariantCulture, $"{BackupFolder.PackagesFolder}/{OfflineManifestSerializer.MaxPackages}");

    /// <summary>A package in the driver store that passed every check, with the files to copy.</summary>
    internal sealed record StoredPackage(PackageInf Inf, IReadOnlyList<(string Source, string Relative)> Files);

    /// <summary>
    /// The drivers this PC can save, read from the driver store and the devices Windows knows, connected or not. A
    /// local read: no network, no admin rights.
    /// </summary>
    public static BackupList Find(TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var packages = DriverStore.ReadPackages(out var unread);
        var (present, notPresent) = DeviceScanner.ScanWithNotPresent();
        return new BackupList(BackupSelection.Find(packages, present, notPresent, platform), unread);
    }

    /// <summary>
    /// Checks the chosen drivers (from <see cref="Find"/>) and copies them with a manifest and a README into a new
    /// folder in <paramref name="picked"/>. A driver that can't be saved is reported and the others go on. When the
    /// copying itself fails or is cancelled, the folder is removed again.
    /// </summary>
    /// <param name="readme">The README text, in the user's language.</param>
    /// <exception cref="IOException">The folder can't be written (full, read-only, removed).</exception>
    /// <exception cref="UnauthorizedAccessException">The user may not write there.</exception>
    public static Task<BackupSaveOutcome> SaveAsync(
        string picked,
        IReadOnlyList<BackupItem> chosen,
        string readme,
        SystemInfo system,
        TargetPlatform platform,
        IProgress<UpdateEvent>? progress,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(picked);
        ArgumentNullException.ThrowIfNull(chosen);
        ArgumentNullException.ThrowIfNull(readme);
        ArgumentNullException.ThrowIfNull(system);
        ArgumentNullException.ThrowIfNull(platform);
        string model = string.Join(" ", new[] { system.SystemManufacturer, system.SystemProductName }.Where(s => !string.IsNullOrWhiteSpace(s)));

        // WHY not ct for Task.Run: it throws when the token is already cancelled, and a cancel is a result here.
        return Task.Run(
            () => Save(picked, chosen, readme, model.Length > 0 ? model : null, platform, DateOnly.FromDateTime(DateTime.Now), package => ReadStored(package, platform, ct), progress, ct),
            CancellationToken.None);
    }

    /// <param name="read">Reads and verifies a driver store package (<see cref="ReadStored"/>); a test seam.</param>
    /// <param name="readBack">See <see cref="PackageFolder.ReadBack"/>.</param>
    internal static BackupSaveOutcome Save(
        string picked,
        IReadOnlyList<BackupItem> chosen,
        string readme,
        string? pcModel,
        TargetPlatform platform,
        DateOnly today,
        Func<StorePackage, StoredPackage> read,
        IProgress<UpdateEvent>? progress,
        CancellationToken ct,
        Func<string, (string Sha256, long Bytes)>? readBack = null)
    {
        var entries = new BackupSaveEntry[chosen.Count];
        var ready = new List<(int Index, StoredPackage Driver, DriverCandidate Candidate, List<StoredPackage> Addons, List<BackupAddonProblem> Problems)>();
        string? folder = null;
        try
        {
            // WHY everything is checked before anything is written: the free space is then known, and a backup
            // without a single usable driver leaves no folder behind.
            for (int i = 0; i < chosen.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = chosen[i];
                progress?.Report(new BackupChecking(i, chosen.Count, item));
                try
                {
                    var driver = read(item.Package);
                    if (!PackageCheck.CanBeTheDriver(driver.Inf.Inf) || Describe(driver, platform) is not { } candidate)
                    {
                        throw new PackageVerificationException($"{driver.Inf.RelativePath} names no driver version");
                    }

                    // WHY here and not only while copying: there it would end the whole backup, not this one driver.
                    PackageFolder.RequireSafeNames(_longestFolder, driver.Files);

                    var problems = new List<BackupAddonProblem>();
                    ready.Add((i, driver, candidate, ReadAddons(item, read, problems, ct), problems));
                }
                catch (Exception ex) when (IsPackageProblem(ex))
                {
                    entries[i] = new BackupSaveEntry(item, null, ex.Message, []);
                    progress?.Report(new BackupEntryDone(i, entries[i]));
                }
            }

            if (ready.Count == 0)
            {
                return new BackupSaveOutcome(null, entries, false);
            }

            string parent = ParentFor(picked);
            PackageFolder.RequireFreeSpace(parent, ready.Sum(r => Size(r.Driver) + r.Addons.Sum(Size)));
            folder = CreateFolder(parent, today);
            int number = 0;

            // WHY network drivers first: they get the lowest numbers, where a person looks for them in Windows' setup. WHY the connected
            // ones before the others: those are what the PC goes online with.
            foreach (var (index, driver, candidate, addons, problems) in ready.OrderByDescending(r => IsNetwork(chosen[r.Index])).ThenByDescending(r => chosen[r.Index].Connected))
            {
                var item = chosen[index];
                progress?.Report(new BackupCopying(index, chosen.Count, item));
                string own = NextFolder(IsNetwork(item) ? PackageFolder.NetworkLabel : null, item.Devices[0].DisplayName, driver);
                var files = PackageFolder.Write(folder, own, driver.Files, ct, readBackNow: false);
                var savedAddons = new List<BackupAddon>(addons.Count);
                foreach (var addon in addons)
                {
                    string addonFolder = NextFolder("Addon", Path.GetFileNameWithoutExtension(addon.Inf.RelativePath), addon);
                    savedAddons.Add(new BackupAddon { Folder = addonFolder, Inf = addon.Inf.RelativePath, Files = PackageFolder.Write(folder, addonFolder, addon.Files, ct, readBackNow: false) });
                }

                var saved = new BackupPackage
                {
                    Folder = own,
                    Inf = driver.Inf.RelativePath,
                    Files = files,
                    DeviceName = item.Devices[0].DisplayName,
                    NetworkAdapter = IsNetwork(item),
                    Candidate = OfflineCandidate.From(candidate),
                    Addons = savedAddons,
                };
                entries[index] = new BackupSaveEntry(item, saved, null, problems);
                progress?.Report(new BackupEntryDone(index, entries[index]));
            }

            // WHY only when everything is written: a stick with less room than it says writes the later files over the first ones.
            var written = entries.Where(e => e.Saved is not null).ToList();
            for (int i = 0; i < written.Count; i++)
            {
                progress?.Report(new BackupReadingBack(i, written.Count, written[i].Item));
                var saved = written[i].Saved!;
                PackageFolder.ReadBack(folder, saved.Folder, saved.Files, ct, readBack: readBack);
                foreach (var addon in saved.Addons)
                {
                    PackageFolder.ReadBack(folder, addon.Folder, addon.Files, ct, readBack: readBack);
                }
            }

            WriteManifest(folder, readme, new BackupManifest
            {
                Kind = BackupManifest.BackupKind,
                CreatedUtc = DateTimeOffset.UtcNow,
                ToolVersion = ProductInfo.Version,
                PcModel = pcModel,
                Packages = [.. entries.Select(e => e.Saved).OfType<BackupPackage>()],
            });
            return new BackupSaveOutcome(folder, entries, false);

            static bool IsNetwork(BackupItem item) => item.Devices.Any(NetworkAdapters.IsNetworkAdapter);
            string NextFolder(string? kind, string name, StoredPackage package) =>
                PackageFolderName.For(BackupFolder.PackagesFolder, ++number, kind, name, package.Files.Select(f => f.Relative));
        }
        catch (Exception ex)
        {
            // WHY the whole folder: half a backup looks like a whole one, and nobody finds out before the reinstall.
            // If it can't be deleted (stick pulled out), it has no manifest, so the restore refuses it.
            if (folder is not null)
            {
                PackageFolder.TryDelete(folder);
            }

            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                return new BackupSaveOutcome(null, [], true);
            }

            throw;
        }
    }

    private static List<StoredPackage> ReadAddons(BackupItem item, Func<StorePackage, StoredPackage> read, List<BackupAddonProblem> problems, CancellationToken ct)
    {
        var addons = new List<StoredPackage>();
        foreach (var package in item.Addons)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var addon = read(package);

                // WHY the restore's own rule here too: an add-on it would refuse must not be in the folder.
                RequireAddon(addon.Inf);
                PackageFolder.RequireSafeNames(_longestFolder, addon.Files);
                addons.Add(addon);
            }
            catch (Exception ex) when (IsPackageProblem(ex))
            {
                problems.Add(new BackupAddonProblem(package, ex.Message));
            }
        }

        return addons;
    }

    /// <summary>What a problem with one package throws; anything else is a bug and ends the backup.</summary>
    private static bool IsPackageProblem(Exception ex) =>
        ex is PackageVerificationException or InfFormatException or Win32Exception or IOException or UnauthorizedAccessException;

    /// <summary>
    /// The store's copy of a package, checked: still the one that was listed, and covered by Microsoft's WHQL signature.
    /// </summary>
    internal static StoredPackage ReadStored(StorePackage package, TargetPlatform platform, CancellationToken ct)
    {
        string storeInf = DriverBackup.DriverStoreInf(package.PublishedName);
        string folder = Path.GetDirectoryName(storeInf)!;

        // WHY without .pnf: Windows makes that file from the INF for itself; it is no part of the package.
        var files = PackageFolder.ListFiles(folder, name => name.EndsWith(".pnf", StringComparison.OrdinalIgnoreCase));
        var names = files.Select(f => f.Relative).ToList();
        var inf = ReadInf(folder, Path.GetFileName(storeInf), names, platform, out var infs, out var unreadable);

        // WHY: Windows gives a free oemN.inf name to the next package it adds, so the name alone may mean another one by now.
        if (!string.Equals(inf.RelativePath, package.OriginalName, StringComparison.OrdinalIgnoreCase) || inf.Inf.DriverVersion != package.Inf.DriverVersion)
        {
            throw new PackageVerificationException($"{package.PublishedName} changed since the list was read; read the list again");
        }

        Verify(folder, inf, infs, names, unreadable, ct);
        return new StoredPackage(inf, files);
    }

    /// <summary>
    /// The folder the new backup goes into: the picked one, or the one next to it when the picked folder is itself a
    /// backup (the user opened the last one), whatever it is called.
    /// </summary>
    internal static string ParentFor(string picked)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        return IsBackup(full) && Path.GetDirectoryName(full) is { } parent ? parent : full;
    }

    /// <summary>
    /// Whether the folder itself is a driver backup. WHY the manifest is read when the name doesn't say so: many
    /// programs have a <c>manifest.json</c>.
    /// </summary>
    private static bool IsBackup(string folder)
    {
        if (!HasManifest(folder))
        {
            return false;
        }

        if (Path.GetFileName(folder).StartsWith(BackupFolder.Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            BackupManifestSerializer.ReadFile(Path.Combine(folder, BackupFolder.ManifestFile));
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string CreateFolder(string parent, DateOnly today) => ShellUser.RunForChosenFile(() =>
    {
        for (int attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            string folder = Path.Combine(parent, BackupFolder.Name(today, attempt));
            if (!Directory.Exists(folder) && !File.Exists(folder))
            {
                return Directory.CreateDirectory(folder).FullName;
            }
        }

        throw new IOException($"{parent} already holds {MaxAttempts} backups of today.");
    });

    /// <summary>WHY last: a folder with a manifest is a whole backup; one without was never finished.</summary>
    private static void WriteManifest(string folder, string readme, BackupManifest manifest)
    {
        BackupManifestSerializer.Validate(manifest);
        string json = BackupManifestSerializer.Serialize(manifest);
        ShellUser.RunForChosenFile(() =>
        {
            File.WriteAllText(Path.Combine(folder, BackupFolder.ReadmeFile), readme.ReplaceLineEndings("\r\n"));

            // WHY a temporary file first: a stick pulled out halfway must not leave a cut manifest.
            string temp = Path.Combine(folder, BackupFolder.ManifestFile + ".tmp");
            File.WriteAllText(temp, json);
            File.Move(temp, Path.Combine(folder, BackupFolder.ManifestFile));
        });
    }

    private static long Size(StoredPackage package) => package.Files.Sum(f => new FileInfo(f.Source).Length);

    /// <summary>What the package's INF says about itself, or null without a readable version and date.</summary>
    private static DriverCandidate? Describe(StoredPackage package, TargetPlatform platform) =>
        package.Inf.AsCandidate(
            new DriverCandidate
            {
                Source = SourceName,
                Id = package.Inf.RelativePath,
                Title = package.Inf.RelativePath,
                Version = default,
                Date = default,
                SizeBytes = Size(package),
            },
            platform);

    /// <summary>
    /// The picked folder itself when it is a backup (whatever the user renamed it to), otherwise the backup folders
    /// directly in it, newest first. A folder whose own manifest can't be used still counts when it holds no backups:
    /// <see cref="Check"/> then says what is wrong with it.
    /// </summary>
    /// <exception cref="IOException">The folder can't be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder can't be read.</exception>
    public static IReadOnlyList<string> FindFolders(string picked)
    {
        ArgumentException.ThrowIfNullOrEmpty(picked);
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(picked));
        if (IsBackup(full))
        {
            return [full];
        }

        int dated = BackupFolder.Prefix.Length + "yyyy-MM-dd".Length;

        // By date, then by the day's attempt; a longer name is a higher attempt ("-10" after "-2").
        List<string> inside = [.. Directory.EnumerateDirectories(full, BackupFolder.Prefix + "*")
            .Where(HasManifest)
            .Select(f => (Folder: f, Name: Path.GetFileName(f)))
            .OrderByDescending(f => f.Name[..Math.Min(dated, f.Name.Length)], StringComparer.OrdinalIgnoreCase)
            .ThenByDescending(f => f.Name.Length)
            .ThenByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f => f.Folder)];
        return inside.Count > 0 ? inside : HasManifest(full) ? [full] : [];
    }

    /// <summary>WHY to warn about it: reinstalling Windows usually erases exactly this drive, and with it the backup.</summary>
    public static bool IsOnWindowsDrive(string folder) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(folder)), Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase);

    private static bool HasManifest(string folder) => File.Exists(Path.Combine(folder, BackupFolder.ManifestFile));

    /// <summary>
    /// The backup's drivers ranked against <paramref name="present"/> (this PC's devices now). Devices no driver names
    /// come back as <see cref="UpdateStatus.NotFound"/>. A device whose driver is already as new, but which lacks an
    /// extension INF saved with it, is an update with <see cref="DeviceUpdateCheck.MissingAddons"/>.
    /// </summary>
    /// <param name="store">The packages in the driver store; a test seam, read from Windows when null.</param>
    /// <exception cref="InvalidDataException">The folder is not a driver backup this version can use.</exception>
    public static BackupCheck Check(string folder, IReadOnlyList<Device> present, TargetPlatform platform, Func<IReadOnlyList<StorePackage>>? store = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(present);
        ArgumentNullException.ThrowIfNull(platform);
        string path = Path.Combine(folder, BackupFolder.ManifestFile);
        if (!File.Exists(path))
        {
            throw new InvalidDataException("The folder is not a driver backup.");
        }

        var manifest = BackupManifestSerializer.ReadFile(path);
        var packages = new Dictionary<DriverCandidate, BackupPackage>(ReferenceEqualityComparer.Instance);
        var unusable = new List<UnusableBackupPackage>();
        foreach (var package in manifest.Packages)
        {
            try
            {
                // WHY the INF and not the manifest's description: the reinstalled Windows may be another version, and
                // only the INF says which devices it lists for that one. Its signature is checked before the install.
                string inf = package.Inf;
                var read = PackageInf.Read(inf, DriverInf.Load(PackageFolder.PathIn(PackageFolder.PathIn(folder, package.Folder), inf)), platform);
                var template = package.Candidate.ToCandidate() with { Source = SourceName, Id = read.RelativePath, Title = read.RelativePath };
                if (!PackageCheck.CanBeTheDriver(read.Inf) || read.AsCandidate(template, platform) is not { } candidate)
                {
                    throw new InfFormatException($"{inf} is not a device driver's INF");
                }

                packages[candidate] = package;
            }
            catch (Exception ex) when (ex is InfFormatException or IOException or UnauthorizedAccessException)
            {
                unusable.Add(new UnusableBackupPackage(package, ex.Message));
            }
        }

        var (devices, gpus, components) = UpdateChecker.Checkable(present);
        var candidates = packages.Keys.ToList();
        var addons = new AddonFinder(folder, packages, present, platform, store ?? (() => DriverStore.ReadPackages(out _)));
        var results = devices
            .Select(d => new DeviceResult(d, addons.Complete(DriverRanker.Check(d, platform, candidates, replaceGeneric: true)), null, false))
            .ToArray();
        return new BackupCheck(folder, manifest, new CheckRun(results, [], false, gpus, components), packages, unusable)
        {
            AddonRestores = addons.Restores,
            UnusableAddons = addons.Unusable,
        };
    }

    /// <summary>Finds the add-ons that devices with an up-to-date driver lack (<see cref="MissingAddons"/>).</summary>
    private sealed class AddonFinder(
        string folder,
        IReadOnlyDictionary<DriverCandidate, BackupPackage> packages,
        IReadOnlyList<Device> present,
        TargetPlatform platform,
        Func<IReadOnlyList<StorePackage>> readStore)
    {
        private readonly Dictionary<BackupAddon, AddonExtension?> _read = new(ReferenceEqualityComparer.Instance);
        private readonly bool _recorded = MissingAddons.AreRecorded(present, platform);
        private IReadOnlyList<StorePackage>? _store;

        public Dictionary<DriverCandidate, AddonRestore> Restores { get; } = new(ReferenceEqualityComparer.Instance);

        public List<UnusableBackupAddon> Unusable { get; } = [];

        /// <summary>The check itself, or an update with the missing add-ons when the driver needs none.</summary>
        public DeviceUpdateCheck Complete(DeviceUpdateCheck check)
        {
            if (check.Status != UpdateStatus.UpToDate)
            {
                return check;
            }

            // Only the add-ons saved with a driver that fits this device and Windows.
            var drivers = check.Rejected
                .Where(r => r.Reason is RejectReason.NotNewerVersion or RejectReason.OlderDate or RejectReason.LessSpecificMatch)
                .Select(r => packages[r.Candidate])
                .ToList();
            var addons = drivers.SelectMany(p => p.Addons).ToList();
            var extensions = addons.Select(a => (Addon: a, Extension: Read(a))).Where(a => a.Extension is not null).ToList();
            if (extensions.Count == 0)
            {
                return check;
            }

            _store ??= readStore();
            var missing = MissingAddons.Find(check.Device, extensions.Select(e => e.Extension!), _store, _recorded, platform);
            if (missing.Count == 0)
            {
                return check;
            }

            // WHY copies of the candidates: each device's plan item must find its own add-ons, and two devices of one
            // kind get the same candidates.
            var found = missing.Select(offer => (
                Offer: offer with { Candidate = offer.Candidate with { } },
                extensions.First(e => ReferenceEquals(e.Extension!.Candidate, offer.Candidate)).Addon)).ToList();
            Restores[found[0].Offer.Candidate] = new AddonRestore(found, [.. addons.Where(a => Read(a) is null && !Unusable.Any(u => ReferenceEquals(u.Addon, a)))]);
            return check with { Status = UpdateStatus.UpdateAvailable, Best = found[0].Offer, MissingAddons = [.. found.Select(f => f.Offer)] };
        }

        /// <summary>The add-on when it is an extension INF for this Windows; null for a component's driver or an unusable one.</summary>
        private AddonExtension? Read(BackupAddon addon)
        {
            if (_read.TryGetValue(addon, out var known))
            {
                return known;
            }

            AddonExtension? extension = null;
            try
            {
                // Its signature is checked before the install, as for the drivers.
                var inf = PackageInf.Read(addon.Inf, DriverInf.Load(PackageFolder.PathIn(PackageFolder.PathIn(folder, addon.Folder), addon.Inf)), platform);
                RequireAddon(inf);
                var template = new DriverCandidate { Source = SourceName, Id = inf.RelativePath, Title = inf.RelativePath, Version = default, Date = default, SizeBytes = addon.Files.Sum(f => f.Bytes) };
                if (inf.Inf.ExtensionId is { } id && inf.AsCandidate(template, platform) is { } candidate)
                {
                    extension = new AddonExtension(id, candidate);
                }
                else if (inf.Inf.ClassGuid == StoreCleanup.ExtensionClass)
                {
                    throw new InfFormatException($"{inf.RelativePath} names no ExtensionId, date or version");
                }
            }
            catch (Exception ex) when (IsPackageProblem(ex))
            {
                Unusable.Add(new UnusableBackupAddon(addon, ex.Message));
            }

            return _read[addon] = extension;
        }
    }

    /// <summary>
    /// Copies a planned driver and its add-ons from the backup into the run's admin-only work folder. WHY a damaged
    /// add-on doesn't fail the driver: the driver is verified on its own and works without it, and after a reinstall
    /// it may be the one that brings the network back. The add-on itself is never used.
    /// </summary>
    internal static Task<Updater.Fetched> CopyToWorkAsync(BackupCheck backup, Updater.FolderItem item, CancellationToken ct) => Task.Run(
        () =>
        {
            item.Progress?.Report(new CopyStarted(item.Index, item.Count, item.Item.Device));
            string dir = Directory.CreateDirectory(Path.Combine(item.RunDir, (item.Index + 1).ToString(CultureInfo.InvariantCulture))).FullName;
            string copy = Path.Combine(dir, "copy");
            long total = 0;
            IReadOnlyList<BackupAddon> addons;
            if (backup.AddonRestores.TryGetValue(item.Offer.Candidate, out var restore))
            {
                addons = AddonsOf(restore);
            }
            else
            {
                var package = backup.Packages[item.Offer.Candidate];
                total = PackageFolder.Read(backup.Folder, package.Folder, package.Files, copy, Mismatch, ct, OfflineDrivers.CopyReport(item.Index, item.Progress));
                addons = package.Addons;
            }

            var errors = new Dictionary<int, string>();
            for (int i = 0; i < addons.Count; i++)
            {
                var addon = addons[i];
                try
                {
                    total += PackageFolder.Read(backup.Folder, addon.Folder, addon.Files, AddonFolder(dir, i), Mismatch, ct);
                }
                catch (Exception ex) when (IsPackageProblem(ex))
                {
                    errors[i] = ex.Message;
                }
            }

            item.Progress?.Report(new CopyFinished(item.Index, total));
            return new Updater.Fetched(item.Offer, copy, item.Source) { AddonErrors = errors };
        },
        ct);

    /// <summary>
    /// The verified driver of a copied package for the device as it is now, with its verified add-ons; null with
    /// <paramref name="notAnUpdate"/> when the device's driver is already as new.
    /// </summary>
    /// <exception cref="PackageVerificationException">The driver can't be used.</exception>
    internal static VerifiedPackage? Prepare(BackupCheck backup, Updater.Fetched fetched, Device device, TargetPlatform platform, CancellationToken ct, out string? notAnUpdate)
    {
        notAnUpdate = null;
        if (backup.AddonRestores.TryGetValue(fetched.Offer.Candidate, out var restore))
        {
            return PrepareAddonsOnly(restore, fetched, device, platform, ct);
        }

        var package = backup.Packages[fetched.Offer.Candidate];
        string copy = fetched.Cab;
        var names = package.Files.Select(f => f.Path).ToList();
        var inf = ReadInf(copy, package.Inf, names, platform, out var infs, out var unreadable);
        if (PackageCheck.ChooseUpdate([inf], names, device, fetched.Offer.Candidate, platform, out string? reason, out bool noUpdate, replaceGeneric: true) is not { } choice)
        {
            notAnUpdate = noUpdate ? (package.Addons.Count == 0 ? reason : $"{reason}; its add-ons were not restored, open the backup again for them") : throw new PackageVerificationException(reason!);
            return null;
        }

        Verify(copy, choice.Inf, infs, names, unreadable, ct);
        var (addons, unusable) = PrepareAddons(package.Addons, fetched, platform, ct);
        return new VerifiedPackage(Path.Combine(copy, choice.Inf.RelativePath), choice.Offer, copy)
        {
            AddonInfs = [.. addons.Select(a => a.InfPath)],
            DriverExtensions = [.. addons.Select(a => (a.InfPath, Offer: ExtensionOffer(a, device, platform))).Where(a => a.Offer is not null).Select(a => (a.InfPath, a.Offer!))],
            UnusableAddons = unusable,
        };
    }

    /// <summary>The extensions first, then the components: the order <see cref="Updater.Fetched.AddonErrors"/> counts them in.</summary>
    private static IReadOnlyList<BackupAddon> AddonsOf(AddonRestore restore) => [.. restore.Extensions.Select(e => e.Addon), .. restore.Components];

    /// <summary>
    /// The verified add-ons for a device that keeps its driver. Whether the device got one of them meanwhile is left to
    /// Windows, which refuses an extension that is not newer.
    /// </summary>
    /// <exception cref="PackageVerificationException">None of the extensions can be used.</exception>
    private static VerifiedPackage PrepareAddonsOnly(AddonRestore restore, Updater.Fetched fetched, Device device, TargetPlatform platform, CancellationToken ct)
    {
        var (verified, unusable) = PrepareAddons(AddonsOf(restore), fetched, platform, ct);

        var extensions = new List<(string InfPath, DriverOffer Offer)>();
        foreach (var (_, addon) in restore.Extensions)
        {
            if (verified.FirstOrDefault(v => ReferenceEquals(v.Addon, addon)) is not { } found)
            {
                continue;
            }

            if (ExtensionOffer(found, device, platform) is { } offer)
            {
                extensions.Add((found.InfPath, offer));
            }
            else
            {
                unusable.Add((addon.Inf, "it does not fit the device"));
            }
        }

        if (extensions.Count == 0)
        {
            throw new PackageVerificationException(string.Join("; ", unusable.Select(u => $"{u.Inf}: {u.Reason}")));
        }

        return new VerifiedPackage(extensions[0].InfPath, extensions[0].Offer, Path.GetDirectoryName(fetched.Cab)!)
        {
            Extensions = extensions,
            AddonInfs = [.. verified.Where(v => restore.Components.Any(c => ReferenceEquals(c, v.Addon))).Select(v => v.InfPath)],
            UnusableAddons = unusable,
        };
    }

    /// <summary>
    /// The verified extension INF as an offer for the device, or null when it is none or does not fit. WHY not the
    /// check's own offer: that one came from the INF before its signature was checked, and for the device as it was then.
    /// </summary>
    private static DriverOffer? ExtensionOffer(VerifiedAddon addon, Device device, TargetPlatform platform)
    {
        var template = new DriverCandidate { Source = SourceName, Id = addon.Inf.RelativePath, Title = addon.Inf.RelativePath, Version = default, Date = default };
        if (addon.Inf.Inf.ExtensionId is null || addon.Inf.AsCandidate(template, platform) is not { } candidate)
        {
            return null;
        }

        List<string> ids = [.. device.HardwareIds, .. device.CompatibleIds];
        int index = ids.FindIndex(id => candidate.HardwareIds.Contains(id, StringComparer.OrdinalIgnoreCase));
        return index < 0 ? null : new DriverOffer(candidate, ids[index], index);
    }

    /// <param name="InfPath">Its INF in the admin-only work folder.</param>
    internal sealed record VerifiedAddon(BackupAddon Addon, PackageInf Inf, string InfPath);

    /// <summary>The add-ons that passed every check, and the others with the reason (see <see cref="CopyToWorkAsync"/>).</summary>
    internal static (List<VerifiedAddon> Verified, List<(string Inf, string Reason)> Unusable) PrepareAddons(
        IReadOnlyList<BackupAddon> addons, Updater.Fetched fetched, TargetPlatform platform, CancellationToken ct)
    {
        string dir = Path.GetDirectoryName(fetched.Cab)!;
        var verified = new List<VerifiedAddon>(addons.Count);
        var unusable = new List<(string Inf, string Reason)>();
        for (int i = 0; i < addons.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var addon = addons[i];
            if (fetched.AddonErrors.TryGetValue(i, out string? error))
            {
                unusable.Add((addon.Inf, error));
                continue;
            }

            try
            {
                string folder = AddonFolder(dir, i);
                var names = addon.Files.Select(f => f.Path).ToList();
                var inf = ReadInf(folder, addon.Inf, names, platform, out var all, out var unreadable);
                RequireAddon(inf);
                Verify(folder, inf, all, names, unreadable, ct);
                verified.Add(new VerifiedAddon(addon, inf, Path.Combine(folder, inf.RelativePath)));
            }
            catch (Exception ex) when (IsPackageProblem(ex))
            {
                unusable.Add((addon.Inf, ex.Message));
            }
        }

        return (verified, unusable);
    }

    private static string AddonFolder(string itemDir, int index) =>
        Path.Combine(itemDir, string.Create(CultureInfo.InvariantCulture, $"addon{index + 1}"));

    private static void RequireAddon(PackageInf inf)
    {
        if (!PackageCheck.CanBeAnAddon(inf))
        {
            throw new PackageVerificationException(inf.HardwareIds.Count == 0
                ? $"{inf.RelativePath} is not for this version of Windows"
                : $"{inf.RelativePath} is not an add-on of another driver (extension INF or software component)");
        }
    }

    /// <summary>The package's own INF <paramref name="name"/> ('/' or '\' separated) among all it holds.</summary>
    private static PackageInf ReadInf(
        string folder,
        string name,
        List<string> files,
        TargetPlatform platform,
        out IReadOnlyList<PackageInf> infs,
        out IReadOnlyDictionary<string, string> unreadable)
    {
        infs = PackageVerifier.ReadInfs(folder, files, platform, out unreadable);
        string path = name.Replace('/', '\\');
        return infs.FirstOrDefault(i => string.Equals(i.RelativePath, path, StringComparison.OrdinalIgnoreCase))
            ?? throw new PackageVerificationException($"{path}: {unreadable.GetValueOrDefault(path, "not in the package")}");
    }

    /// <summary>
    /// WHY accepting an unreachable revocation server, when saving and when restoring: the PC may have no internet,
    /// right after a reinstall most of all. Windows checked the signature when it took the package in, and a
    /// certificate known to be revoked still fails here.
    /// </summary>
    private static void Verify(string folder, PackageInf inf, IReadOnlyList<PackageInf> infs, List<string> files, IReadOnlyDictionary<string, string> unreadable, CancellationToken ct) =>
        PackageVerifier.VerifyImported(folder, inf, infs, files, unreadable, ExpectedSigner.MicrosoftWhql, ct, acceptRevocationOffline: true);
}
