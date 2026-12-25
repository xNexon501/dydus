using System.Globalization;
using Dydus.Core;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Offline;
using Dydus.Sources;
using Dydus.Sources.Download;
using Dydus.Sources.Gpu;
using Dydus.Sources.Intel;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>A package is being copied from the offline folder into the admin-only work folder.</summary>
public sealed record CopyStarted(int Index, int Count, Device Device) : UpdateEvent;

/// <summary>How much of the package is copied; sent for every new percent.</summary>
public sealed record CopyProgressed(int Index, long Bytes, long Total) : UpdateEvent;

/// <summary>The package's files are in the work folder and match the folder's manifest.</summary>
public sealed record CopyFinished(int Index, long Bytes) : UpdateEvent;

/// <summary>A verified package is being written into the offline folder and read back.</summary>
public sealed record SaveStarted(int Index) : UpdateEvent;

/// <summary>How much of the package is written, or read back; sent for every new percent.</summary>
public sealed record SaveProgressed(int Index, int Percent, bool ReadingBack) : UpdateEvent;

/// <summary>A verified package was written into the offline folder.</summary>
/// <param name="Folder">The package's folder in it.</param>
public sealed record PackageSaved(int Index, string Folder, long Bytes) : UpdateEvent;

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

    /// <summary>The folder's drive gave back other data than it got, so the package was removed again.</summary>
    BadDrive,

    Cancelled,
}

/// <param name="Folder">The package's folder in the offline folder; null when it is not there.</param>
public sealed record OfflineSaveEntry(Device Device, OfflineSaveResult Result, string? Message, string? Folder);

/// <param name="Entries">One per planned item, in plan order, then one per graphics card.</param>
public sealed record OfflineDownloadOutcome(IReadOnlyList<OfflineSaveEntry> Entries, bool Cancelled);

/// <summary>
/// The offline folder's packages ranked against this PC's devices, ready for <see cref="UpdatePlanner.Plan"/> and
/// <see cref="Updater.RunAsync(IReadOnlyList{DeviceUpdateCheck}, IReadOnlyList{CardPlan}, OfflineCheck, TargetPlatform, HistoryFile, UpdateOptions, IProgress{UpdateEvent}?, Action{string}?, CancellationToken)"/>.
/// </summary>
/// <param name="Packages">Which package each candidate of <paramref name="Run"/> comes from (by reference), Intel's graphics drivers too.</param>
public sealed record OfflineCheck(string Folder, OfflineManifest Manifest, CheckRun Run, IReadOnlyDictionary<DriverCandidate, OfflinePackage> Packages)
{
    /// <summary>The graphics cards of this PC, compared with the folder's drivers for them (<see cref="GpuChecker.CheckFolder"/>).</summary>
    public IReadOnlyList<GpuCheck> Cards { get; init; } = [];

    /// <summary>Which installer each offer of NVIDIA and AMD among <see cref="Cards"/> comes from (by reference).</summary>
    internal IReadOnlyDictionary<GpuDriverOffer, OfflineCard> Installers { get; init; } = new Dictionary<GpuDriverOffer, OfflineCard>();

    /// <summary>Whether the card's offer comes from this folder.</summary>
    internal bool Has(GpuDriverOffer offer) => offer.Package is { } package ? Packages.ContainsKey(package.Candidate) : Installers.ContainsKey(offer);
}

/// <summary>
/// Drivers for a PC without internet, carried on a USB stick in three steps: <see cref="SaveList"/> on that PC,
/// <see cref="DownloadAsync"/> on a PC with internet (after a check of the list with
/// <see cref="UpdateChecker.CheckAsync"/>), then <see cref="Check"/> and the install on the first PC again.
/// <para>Every write to the folder runs as the logged-on user; <see cref="PackageFolder"/> says why.</para>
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
          maker's catalog, the Microsoft Update Catalog, and Intel, NVIDIA or AMD), with their SHA-256 hashes.

        How to use it:
        1. On the PC without internet: DYDUŚ > Tools > PC without internet > Save device list.
        2. On a PC with internet: DYDUŚ > Tools > Download drivers, then choose this folder.
        3. Back on the PC without internet: DYDUŚ > Tools > Install from folder.
        Every package is checked again (signature, and that it fits the device) before it is installed.
        You can delete this folder when you no longer need it.

        """;

    /// <summary>Said of a file in the folder that is not the one the manifest lists.</summary>
    internal const string NotTheDownloadedFile = "on the stick is not the file that was downloaded (size or SHA-256 differs); download it again";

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
        var dump = UpdateChecker.TakeDump();
        var list = DumpAnonymizer.Anonymize(dump with { Graphics = GpuChecker.FactsOf(dump.Devices) });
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
    /// <param name="cards">
    /// Graphics cards of the list with a driver to install (<see cref="GpuChecker.CheckListAsync"/>). Their rows come right after the plan's.
    /// </param>
    public static async Task<OfflineDownloadOutcome> DownloadAsync(
        string folder,
        HardwareDump list,
        IReadOnlyList<DeviceUpdateCheck> plan,
        IReadOnlyList<GpuCheck> cards,
        TargetPlatform platform,
        int maxParallelDownloads,
        IProgress<UpdateEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(platform);
        if (cards.Any(c => !c.HasUpdate))
        {
            throw new ArgumentException("A graphics card's check offers no update.", nameof(cards));
        }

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

        var contents = new Contents(folder, list, manifest?.Packages.ToList() ?? [], manifest?.Cards.ToList() ?? []);
        var packages = contents.Packages;

        // Intel's graphics driver is a package like the others; null for the cards with an installer.
        List<DeviceUpdateCheck?> items = [.. plan, .. cards.Select(c => c.Offer!.Package is { } package ? new DeviceUpdateCheck(c.Gpu.Device, UpdateStatus.UpdateAvailable, package, ManualOnly: false, Rejected: []) : null)];
        var entries = new OfflineSaveEntry?[items.Count];
        void NotSaved(int index, OfflineSaveEntry entry)
        {
            entries[index] = entry;
            progress?.Report(new PackageNotSaved(index, entry));
        }

        var todo = new List<int>();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not { } item)
            {
                continue;
            }

            if (packages.FirstOrDefault(p => SamePackage(p.Candidate, item.Best!.Candidate)) is { } kept)
            {
                NotSaved(i, new OfflineSaveEntry(item.Device, OfflineSaveResult.AlreadyInFolder, null, kept.Folder));
            }
            else
            {
                todo.Add(i);
            }
        }

        // WHY: without a network driver the rest of the folder is all that PC gets, and a download may be stopped halfway.
        todo = [.. todo.OrderByDescending(i => NetworkAdapters.IsNetworkAdapter(items[i]!.Device))];

        var installers = new List<OfflineCards.Wanted>();
        foreach (var wanted in OfflineCards.ByInstaller(cards.Select((c, i) => (plan.Count + i, c)).Where(c => c.c.Offer!.Package is null)))
        {
            if (contents.KeepInstaller(wanted) is { } there)
            {
                foreach (var (index, card) in wanted.Cards)
                {
                    NotSaved(index, new OfflineSaveEntry(card.Device, OfflineSaveResult.AlreadyInFolder, null, there));
                }
            }
            else
            {
                installers.Add(wanted);
            }
        }

        var run = SecureDirectory.CreateUnique("work");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var catalog = new MicrosoftUpdateCatalogSource(ResponseCache.Default("microsoft-catalog"), CatalogPace.Shared, log, (wait, token) =>
        {
            progress?.Report(new CatalogBusyWait(Updater.CurrentCatalogItem, wait));
            return Task.Delay(wait, token);
        });
        using var downloader = new PackageDownloader(MicrosoftUpdateCatalogSource.DownloadHosts);

        // WHY bigger limits: Intel's graphics packages are 300 to 900 MB, in the catalog and on Intel's own host.
        using var graphics = new PackageDownloader(MicrosoftUpdateCatalogSource.DownloadHosts, maxBytes: PackageDownloader.VendorMaxBytes, totalTimeout: GpuInstallerDownload.TotalTimeout);
        using var intelGraphics = new PackageDownloader(IntelDriverList.Hosts, maxBytes: PackageDownloader.VendorMaxBytes, totalTimeout: GpuInstallerDownload.TotalTimeout);
        var oemDownloaders = todo.Select(i => items[i]!.Best!.Candidate).Where(c => c.Download is not null).Select(c => c.Source).Distinct()
            .ToDictionary(s => s, s => new PackageDownloader(OemCatalogs.Hosts(s)));
        using var files = new RunFiles(Math.Max(1, maxParallelDownloads));
        DownloadRun<Updater.Fetched>? downloads = null;
        DownloadRun<string>? installerDownloads = null;
        bool cancelled = false;
        try
        {
            downloads = ParallelDownloads.Start(
                todo,
                async (index, _, token) =>
                {
                    var item = items[index]!;
                    var found = await Updater.LookupAsync(catalog, item, index, platform, token).ConfigureAwait(false);
                    var from = index >= plan.Count ? (found.Offer.Candidate.Download is not null ? intelGraphics : graphics)
                        : found.Offer.Candidate.Download is not null ? oemDownloaders[found.Offer.Candidate.Source]
                        : downloader;
                    return await Updater.DownloadAsync(catalog, from, item, index, items.Count, found, files, run.FullName, progress, token).ConfigureAwait(false);
                },
                stop.Token);

            // WHY after the others: an installer has about 1 GB, and next to it the network driver would take many times as long.
            var others = downloads.Completion;
            installerDownloads = ParallelDownloads.Start(
                installers,
                async (wanted, n, token) =>
                {
                    await others.WaitAsync(token).ConfigureAwait(false);
                    string directory = Directory.CreateDirectory(Path.Combine(run.FullName, string.Create(CultureInfo.InvariantCulture, $"card{n + 1}"))).FullName;
                    return await OfflineCards.DownloadAsync(folder, wanted, items.Count, directory, progress, token).ConfigureAwait(false);
                },
                stop.Token);
            for (int n = 0; n < todo.Count; n++)
            {
                int index = todo[n];
                var item = items[index]!;
                OfflineSaveEntry entry;
                if (cancelled)
                {
                    entry = new OfflineSaveEntry(item.Device, OfflineSaveResult.Cancelled, Updater.CancelledReason, null);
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
                            ? new OfflineSaveEntry(item.Device, OfflineSaveResult.AlreadyInFolder, null, same.Folder)
                            : SaveOne(contents, index, item, fetched, platform, progress, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        cancelled = true;
                        entry = new OfflineSaveEntry(item.Device, OfflineSaveResult.Cancelled, Updater.CancelledReason, null);
                    }
                    catch (Exception ex)
                    {
                        // WHY every exception: one bad package must not lose the ones already saved; it is reported
                        // and the rest go on.
                        entry = new OfflineSaveEntry(item.Device, ex is DriveReadBackException ? OfflineSaveResult.BadDrive : OfflineSaveResult.Failed, ex.Message, null);
                    }
                }

                entries[index] = entry;
                if (entry.Result != OfflineSaveResult.Saved)
                {
                    progress?.Report(new PackageNotSaved(index, entry));
                }
            }

            for (int n = 0; n < installers.Count; n++)
            {
                var wanted = installers[n];
                string? saved = null;
                (OfflineSaveResult Result, string? Message) problem = (OfflineSaveResult.Cancelled, Updater.CancelledReason);
                try
                {
                    string installer = await installerDownloads.Items[n].WaitAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    (saved, string? message) = SaveInstaller(contents, wanted, installer, platform, progress, ct);
                    problem = (OfflineSaveResult.Failed, message);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    cancelled = true;
                }
                catch (Exception ex)
                {
                    // WHY every exception: as above.
                    problem = (ex is DriveReadBackException ? OfflineSaveResult.BadDrive : OfflineSaveResult.Failed, ex.Message);
                }

                foreach (var (index, card) in wanted.Cards)
                {
                    if (saved is not null)
                    {
                        entries[index] = new OfflineSaveEntry(card.Device, OfflineSaveResult.Saved, null, saved);
                        progress?.Report(new PackageSaved(index, saved, contents.Cards[^1].Files[0].Bytes));
                    }
                    else
                    {
                        NotSaved(index, new OfflineSaveEntry(card.Device, problem.Result, problem.Message, null));
                    }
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

            if (installerDownloads is not null)
            {
                await installerDownloads.Completion.ConfigureAwait(false);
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

    /// <summary>What the folder holds during a download; every change of it is written to the manifest first.</summary>
    /// <param name="List">The device list in the folder.</param>
    private sealed record Contents(string Folder, HardwareDump List, List<OfflinePackage> Packages, List<OfflineCard> Cards)
    {
        /// <summary>WHY the manifest first: a package counts as in the folder once the manifest lists it.</summary>
        public void Add(OfflinePackage package)
        {
            Write(package.Folder, [.. Packages, package], Cards);
            Packages.Add(package);
        }

        /// <inheritdoc cref="Add(OfflinePackage)"/>
        public void Add(OfflineCard card)
        {
            Write(card.Folder, Packages, [.. Cards, card]);
            Cards.Add(card);
        }

        /// <summary>The folder of an installer that is there already, now also for these cards; null when it has to be downloaded.</summary>
        public string? KeepInstaller(OfflineCards.Wanted wanted)
        {
            int i = Cards.FindLastIndex(c => OfflineCards.IsSame(c, wanted.Offer));
            if (i < 0)
            {
                return null;
            }

            var kept = OfflineCards.WithCards(Cards[i], wanted.Cards.Select(c => c.Card)) ?? Cards[i];
            if (kept != Cards[i] || i < Cards.Count - 1)
            {
                // WHY to the end: the last entry for a card is the one that gets installed, and the maker offers this one now (it took
                // a newer release back).
                List<OfflineCard> cards = [.. Cards.Where((_, n) => n != i), kept];
                WriteManifest(Folder, List, Packages, cards);
                Cards.RemoveAt(i);
                Cards.Add(kept);
            }

            return kept.Folder;
        }

        private void Write(string added, List<OfflinePackage> packages, List<OfflineCard> cards)
        {
            try
            {
                WriteManifest(Folder, List, packages, cards);
            }
            catch
            {
                // WHY removed: a package the manifest doesn't list is never installed, and a later run would not know it.
                PackageFolder.TryDelete(PackageFolder.PathIn(Folder, added));
                throw;
            }
        }
    }

    /// <summary>Verifies a downloaded installer and writes it into the folder.</summary>
    /// <returns>Its folder there, or why it is not the maker's own.</returns>
    private static (string? Folder, string? Problem) SaveInstaller(
        Contents contents, OfflineCards.Wanted wanted, string installer, TargetPlatform platform, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        void Report(Func<int, UpdateEvent> what)
        {
            foreach (var (index, _) in wanted.Cards)
            {
                progress?.Report(what(index));
            }
        }

        // WHY held open until it is written: the file that is saved is the file that was checked.
        using var pin = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        Report(i => new VerifyStarted(i));
        if (OfflineCards.Problem(pin, wanted, platform, Path.GetDirectoryName(installer)!, ct) is { } problem)
        {
            return (null, problem);
        }

        Report(i => new PackageVerified(i, Path.GetFileName(installer), GpuUpdater.InstallerSigner(wanted.Offer.Vendor).CommonName));
        Report(i => new SaveStarted(i));
        var first = wanted.Cards[0].Card;
        var (folder, files) = WriteFiles(contents.Folder, contents.Packages, contents.Cards, [(installer, Path.GetFileName(installer))], PackageFolder.GraphicsLabel, OfflineCards.NameOf(first), (percent, back) => Report(i => new SaveProgressed(i, percent, back)), ct);
        var card = OfflineCard.From(wanted.Offer, first, folder, files);
        contents.Add(OfflineCards.WithCards(card, wanted.Cards.Select(c => c.Card)) ?? card);
        return (folder, null);
    }

    /// <summary>Verifies a downloaded package for the listed device and writes it into the folder.</summary>
    private static OfflineSaveEntry SaveOne(
        Contents contents,
        int index,
        DeviceUpdateCheck item,
        Updater.Fetched fetched,
        TargetPlatform platform,
        IProgress<UpdateEvent>? progress,
        CancellationToken ct)
    {
        progress?.Report(new VerifyStarted(index));
        string packageDir = fetched.CreatePackageFolder();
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
                return new OfflineSaveEntry(item.Device, OfflineSaveResult.NotAnUpdate, notAnUpdate, null);
            }

            (kind, files, infName) = (OfflinePackageKind.Folder, PackageFolder.ListFiles(packageDir), Path.GetFileName(verified.InfPath));
        }

        progress?.Report(new PackageVerified(index, infName, ExpectedSigner.MicrosoftWhql.CommonName));
        progress?.Report(new SaveStarted(index));
        var saved = WritePackage(contents.Folder, contents.Packages, kind, files, item, ct, contents.Cards, (percent, back) => progress?.Report(new SaveProgressed(index, percent, back)));
        contents.Add(saved);
        progress?.Report(new PackageSaved(index, saved.Folder, saved.Files.Sum(f => f.Bytes)));
        return new OfflineSaveEntry(item.Device, OfflineSaveResult.Saved, null, saved.Folder);
    }

    /// <summary>
    /// Copies a package's files into a new folder (<see cref="PackageFolderName"/>), hashing each as it goes. A copy that
    /// fails halfway is removed again.
    /// </summary>
    internal static OfflinePackage WritePackage(
        string folder,
        List<OfflinePackage> packages,
        OfflinePackageKind kind,
        IReadOnlyList<(string Source, string Relative)> files,
        DeviceUpdateCheck item,
        CancellationToken ct,
        IReadOnlyCollection<OfflineCard>? cards = null,
        Action<int, bool>? progress = null)
    {
        bool network = NetworkAdapters.IsNetworkAdapter(item.Device);
        var card = GpuDevices.From(item.Device);
        var (relativeFolder, written) = WriteFiles(
            folder,
            packages,
            cards ?? [],
            files,
            network ? PackageFolder.NetworkLabel : card is not null ? PackageFolder.GraphicsLabel : null,
            card is null ? item.Device.DisplayName : OfflineCards.NameOf(card),
            progress,
            ct);
        return new OfflinePackage
        {
            Kind = kind,
            Folder = relativeFolder,
            Files = written,
            DeviceName = item.Device.DisplayName,
            NetworkAdapter = network,
            Candidate = OfflineCandidate.From(item.Best!.Candidate),
        };
    }

    /// <summary>Copies files into the next package folder.</summary>
    /// <param name="label">Put before the name, see <see cref="PackageFolderName.For"/>.</param>
    /// <param name="progress">Gets every new percent, and whether the files are being read back already.</param>
    private static (string Folder, List<OfflineFile> Files) WriteFiles(
        string folder,
        List<OfflinePackage> packages,
        IReadOnlyCollection<OfflineCard> cards,
        IReadOnlyList<(string Source, string Relative)> files,
        string? label,
        string name,
        Action<int, bool>? progress,
        CancellationToken ct)
    {
        if (packages.Count + cards.Count is var count && count >= OfflineManifestSerializer.MaxPackages)
        {
            throw new PackageVerificationException($"The folder already holds {count} packages, the most it may hold.");
        }

        PackageFolder.RequireFreeSpace(folder, files.Sum(f => new FileInfo(f.Source).Length));

        // WHY the folders on the drive too: an earlier run that stopped before its manifest was written left one.
        int number = packages.Select(p => p.Folder).Concat(cards.Select(c => c.Folder)).Concat(ExistingPackageFolders(folder)).Select(PackageFolderName.NumberOf).DefaultIfEmpty(0).Max() + 1;
        string relativeFolder = PackageFolderName.For(OfflineFolder.PackagesFolder, number, label, name, files.Select(f => f.Relative));
        (int, bool) last = (-1, false);
        return (relativeFolder, PackageFolder.Write(folder, relativeFolder, files, ct, p =>
        {
            (int Percent, bool ReadingBack) now = (p.All > 0 ? (int)(p.Done * 100 / p.All) : 100, p.ReadingBack);
            if (now != last)
            {
                last = now;
                progress?.Invoke(now.Percent, now.ReadingBack);
            }
        }));
    }

    private static string[] ExistingPackageFolders(string folder) => ShellUser.RunForChosenFile(() =>
    {
        string packages = Path.Combine(folder, OfflineFolder.PackagesFolder);
        return Directory.Exists(packages) ? Directory.EnumerateDirectories(packages).Select(d => Path.GetFileName(d)).ToArray() : [];
    });

    /// <summary>WHY written to a temporary file first: a stick pulled out halfway must not leave a cut manifest.</summary>
    internal static void WriteManifest(string folder, HardwareDump list, List<OfflinePackage> packages, IReadOnlyList<OfflineCard>? cards = null)
    {
        cards ??= [];
        var manifest = new OfflineManifest
        {
            SchemaVersion = OfflineManifest.SchemaVersionFor(cards),
            CreatedUtc = DateTimeOffset.UtcNow,
            ToolVersion = ProductInfo.Version,
            ListCreatedUtc = list.CreatedUtc,
            Packages = [.. packages],
            Cards = [.. cards],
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

    /// <summary>
    /// The folder's packages ranked against <paramref name="present"/> (this PC's devices now). Devices no package
    /// names come back as <see cref="UpdateStatus.NotFound"/>.
    /// </summary>
    /// <param name="history">See <see cref="GpuChecker.CheckAsync"/>: only for the graphics cards.</param>
    /// <exception cref="InvalidDataException">The folder holds no downloaded drivers, or its manifest is not usable.</exception>
    public static OfflineCheck Check(string folder, IReadOnlyList<Device> present, TargetPlatform platform, InstallHistory? history)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        ArgumentNullException.ThrowIfNull(present);
        ArgumentNullException.ThrowIfNull(platform);
        var manifest = ReadManifest(folder);
        if (manifest is null || manifest.Count == 0)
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
        var installers = OfflineCards.Offers(manifest);
        return new OfflineCheck(folder, manifest, new CheckRun(results, [], false, gpus, components), packages)
        {
            // WHY the last one: it is the newest answer of the card's maker.
            Cards = GpuChecker.CheckFolder(gpus, gpu => installers.FindLast(i => i.Card.IsFor(gpu)).Offer, candidates, platform, history),
            Installers = installers.ToDictionary(i => i.Offer, i => i.Card, (IEqualityComparer<GpuDriverOffer>)ReferenceEqualityComparer.Instance),
        };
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
            string copy = Path.Combine(dir, "copy");
            long total = PackageFolder.Read(
                offline.Folder, package.Folder, package.Files, copy, NotTheDownloadedFile, ct, CopyReport(index, progress));
            progress?.Report(new CopyFinished(index, total));

            // A CAB is the file itself; an unpacked package is its folder.
            string path = package.Kind == OfflinePackageKind.Cab ? PackageFolder.PathIn(copy, package.Files[0].Path) : copy;
            return new Updater.Fetched(offer, path, source) { Folder = dir };
        },
        ct);

    /// <summary>Reports a copy from a folder as <see cref="CopyProgressed"/>.</summary>
    internal static Action<long, long> CopyReport(int index, IProgress<UpdateEvent>? progress) =>
        PackageFolder.ByPercent((done, all) => progress?.Report(new CopyProgressed(index, done, all)));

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
            return PackageVerifier.Verify(fetched.Cab, fetched.CreatePackageFolder(), device, fetched.Offer, platform, ExpectedSigner.MicrosoftWhql, acceptRevocationOffline: true);
        }

        var files = package.Files.Select(f => f.Path.Replace('/', '\\')).ToList();
        var infs = PackageVerifier.ReadInfs(fetched.Cab, files, platform, out var unreadable);
        return OemPackage.Choose(fetched.Cab, files, infs, unreadable, device, fetched.Offer, platform, ct, out notAnUpdate, acceptRevocationOffline: true);
    }

    /// <summary>Whether <paramref name="manifest"/> already holds the package of <paramref name="candidate"/>.</summary>
    public static bool HasPackage(OfflineManifest manifest, DriverCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(candidate);
        return manifest.Packages.Any(p => SamePackage(p.Candidate, candidate));
    }

    /// <summary>Whether <paramref name="manifest"/> already holds the graphics driver of <paramref name="check"/> for its card, as the one to install.</summary>
    public static bool HasCard(OfflineManifest manifest, GpuCheck check)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(check);
        return check.Offer is { } offer && (offer.Package is { } package
            ? HasPackage(manifest, package.Candidate)
            : manifest.Cards.LastOrDefault(c => c.IsFor(check.Gpu)) is { } last && OfflineCards.IsSame(last, offer));
    }

    /// <summary>The same package of the same source, whatever the device it was downloaded for.</summary>
    private static bool SamePackage(OfflineCandidate saved, DriverCandidate wanted) =>
        saved.Source == wanted.Source && saved.Id == wanted.Id && saved.Version == wanted.Version.ToString();
}
