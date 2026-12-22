using System.Globalization;
using Dydus.Core;
using Dydus.Core.Backup;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Sources;
using Dydus.Sources.Download;
using Dydus.Sources.Gpu;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Sources.Oem;
using Dydus.Sources.WindowsUpdate;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>Progress of an update run. <c>Index</c> is the item's position in the plan.</summary>
public abstract record UpdateEvent;

public sealed record DownloadStarted(int Index, int Count, Device Device) : UpdateEvent;

public sealed record DownloadProgressed(int Index, DownloadProgress Progress) : UpdateEvent;

/// <summary>
/// The package is downloaded from <paramref name="Download"/>'s URL (<paramref name="Bytes"/> long) and every hash
/// the source published matched; it waits for its turn to be verified and installed.
/// </summary>
/// <param name="Shared">Another item of the run needs the same file and downloaded it.</param>
public sealed record DownloadFinished(int Index, PackageDownload Download, long Bytes, bool Shared = false) : UpdateEvent;

public sealed record VerifyStarted(int Index) : UpdateEvent;

/// <summary>
/// Every check passed: <paramref name="File"/> (the INF, or a vendor's installer) is signed by
/// <paramref name="Signer"/> and fits the device as it is now. The install comes next.
/// </summary>
public sealed record PackageVerified(int Index, string File, string Signer) : UpdateEvent;

/// <summary>A network driver waits for the other downloads, since its install drops the connection.</summary>
public sealed record WaitingForDownloads(int Index) : UpdateEvent;

/// <summary>
/// The Microsoft Update Catalog asked to slow down: the item's lookup or download waits <c>Wait</c> before its next
/// catalog request.
/// </summary>
public sealed record CatalogBusyWait(int Index, TimeSpan Wait) : UpdateEvent;

public sealed record RestorePointStarted : UpdateEvent;

/// <summary>The user agreed, and System Restore is being turned on for the system drive.</summary>
public sealed record RestorePointTurningOn : UpdateEvent;

/// <summary>System Restore is off; the caller is asked once the first package has passed verification.</summary>
public sealed record RestorePointOff(bool ByPolicy) : UpdateEvent;

/// <summary>The user chose to install without a restore point.</summary>
public sealed record RestorePointSkipped : UpdateEvent;

/// <summary>Windows kept an existing restore point (at most one per 24 hours); it is from before the run, so it covers it.</summary>
public sealed record RestorePointReused(RestorePointHandle Point) : UpdateEvent;

public sealed record RestorePointReady(RestorePointHandle Point) : UpdateEvent;

public sealed record RestorePointNotClosed : UpdateEvent;

/// <param name="Addons">Set when only these add-ons are installed and the driver stays.</param>
public sealed record InstallStarted(int Index, int Count, Device Device, DriverVersion Version, string? Addons = null) : UpdateEvent;

/// <summary>An add-on of the driver was added to the driver store before the install, or was not: <paramref name="Error"/> says why.</summary>
public sealed record AddonStaged(int Index, string Inf, string? Error) : UpdateEvent;

/// <summary>A history entry was saved: one per planned item, whatever happened to it.</summary>
public sealed record EntryRecorded(int Index, HistoryEntry Entry) : UpdateEvent;

public sealed record WorkFolderNotDeleted(string Path, string Error) : UpdateEvent;

public enum UpdateStop
{
    Completed,

    /// <summary>No restore point could be created, so nothing was installed.</summary>
    NoRestorePoint,

    /// <summary>Cancelled (by the user, or in the restore point question); the rest is recorded as not installed.</summary>
    Cancelled,
}

/// <summary>What the user chose when System Restore is off.</summary>
public enum RestorePointChoice
{
    TurnOn,
    ContinueWithout,
    Cancel,
}

/// <param name="SkipRestorePoint">Install without a restore point, without asking.</param>
/// <param name="AskWhenRestoreOff">
/// Asked when System Restore is off; the argument is true when a policy turned it off (then <see cref="RestorePointChoice.TurnOn"/>
/// is not an option and counts as cancel). The token is cancelled when the run no longer needs the answer. Null: the
/// run stops with <see cref="UpdateStop.NoRestorePoint"/>.
/// </param>
public sealed record UpdateOptions(
    bool SkipRestorePoint = false,
    Func<bool, CancellationToken, Task<RestorePointChoice>>? AskWhenRestoreOff = null,
    int MaxParallelDownloads = 3)
{
    /// <summary>The advanced options chosen for the graphics card, see <see cref="GpuOptions"/>. Only a graphics driver's install reads them.</summary>
    public IReadOnlyList<GpuOption> GraphicsOptions { get; init; } = [];
}

/// <param name="Entries">This run's history entries, in plan order.</param>
/// <param name="RestorePointResult">Set when <see cref="UpdateStop.NoRestorePoint"/>.</param>
public sealed record UpdateOutcome(
    IReadOnlyList<HistoryEntry> Entries,
    UpdateStop Stop,
    RestorePointResult? RestorePointResult = null,
    string? RestorePointError = null)
{
    public bool AllSucceeded => Entries.All(e => e.Result is InstallResult.Installed or InstallResult.RebootRequired or InstallResult.KeptCurrent or InstallResult.RolledBack);

    public bool RebootRequired => Entries.Any(e => e is { Result: InstallResult.RebootRequired } or { RestartNeeded: true }
        or { Result: InstallResult.RolledBack, Message: Updater.RestartReason });
}

/// <summary>
/// Runs an update: begins one restore point and downloads the packages in parallel, then, in plan order, verifies
/// and installs one package at a time (backup first, history entry after each), each as soon as its download is
/// done. Needs an elevated process, <see cref="RestorePoint.InitializeComSecurity"/> called before any COM use, and
/// the <see cref="RunLock"/> held by the caller.
/// </summary>
public static class Updater
{
    /// <summary>History message of an item a cancelled run did not install.</summary>
    public const string CancelledReason = "cancelled, not installed";

    /// <summary>History message of an item not installed because no restore point could be created.</summary>
    public const string NoRestorePointReason = "no restore point";

    /// <summary>History message (or its start, when there is more to say) of an install that a restart finishes.</summary>
    public const string RestartReason = "restart Windows to finish";

    /// <summary>A downloaded package whose hash matched, not verified yet.</summary>
    internal sealed record Fetched(DriverOffer Offer, string Cab, string Source)
    {
        /// <summary>The item's own folder in the work folder. WHY not always the file's: items can share one file (<see cref="RunFiles"/>).</summary>
        public string? Folder { get; init; }

        /// <summary>Creates the folder this item's package is unpacked into.</summary>
        public string CreatePackageFolder() =>
            Directory.CreateDirectory(Path.Combine(Folder ?? Path.GetDirectoryName(Cab)!, "package")).FullName;

        /// <summary>Add-ons of a driver backup that could not be copied: their position in the backup's list, and why.</summary>
        public IReadOnlyDictionary<int, string> AddonErrors { get; init; } = new Dictionary<int, string>();
    }

    /// <summary>
    /// The Windows calls of the install loop. WHY not called directly: the loop decides what gets installed and what
    /// the history says (no install without a backup, the GPU guard, cancelling only between packages, one failure
    /// never ending the run), and these let its tests run without Windows.
    /// </summary>
    /// <param name="Prepare">
    /// The verified package of a download for the device as it is now, or a null package with the reason it is not
    /// an update. Throws when the package can't be used.
    /// </param>
    /// <param name="Stage">Adds an add-on's INF to the driver store; returns why that failed, or null.</param>
    /// <param name="InstallExtension">Installs an extension INF on top of the driver of the devices with the offer's matched ID.</param>
    /// <param name="RecordsAddons">See <see cref="MissingAddons.AreRecorded"/>.</param>
    internal sealed record InstallCalls(
        Func<IReadOnlyList<Device>> Scan,
        Func<Fetched, Device, CancellationToken, (VerifiedPackage? Package, string? NotAnUpdate)> Prepare,
        Func<Device, string, string?> Backup,
        Func<string, string?> Stage,
        Func<string, string, InstallAttempt> Update,
        Func<DriverOffer, string, InstallAttempt> InstallExtension,
        Func<IReadOnlyList<Device>, bool> RecordsAddons)
    {
        public static InstallCalls Windows(TargetPlatform platform, AcerPackCheck? pack, FolderPackages? folder = null) => new(
            DeviceScanner.Scan,
            (fetched, device, ct) => folder?.Prepare(fetched, device, ct) ?? PreparePackage(fetched, device, platform, pack, ct),
            DriverBackup.Backup,
            DriverInstaller.Stage,
            DriverInstaller.Update,
            DriverInstaller.InstallExtension,
            devices => MissingAddons.AreRecorded(devices, platform));
    }

    /// <summary>
    /// Packages that come from a folder the user picked instead of a download: a PC without internet's folder
    /// (<see cref="OfflineDrivers"/>) or a driver backup (<see cref="ReinstallBackup"/>).
    /// </summary>
    /// <param name="Copy">Copies a planned package into the run's work folder and checks its files against the manifest.</param>
    /// <param name="Prepare">See <see cref="InstallCalls.Prepare"/>.</param>
    internal sealed record FolderPackages(
        Func<FolderItem, CancellationToken, Task<Fetched>> Copy,
        Func<Fetched, Device, CancellationToken, (VerifiedPackage? Package, string? NotAnUpdate)> Prepare);

    /// <summary>A planned item to copy; <paramref name="Source"/> is what the history names as its source.</summary>
    internal sealed record FolderItem(DeviceUpdateCheck Item, int Index, int Count, DriverOffer Offer, string Source, string RunDir, IProgress<UpdateEvent>? Progress);

    internal sealed record Lookup(DriverOffer Offer, Guid UpdateId, string Source);

    /// <summary>
    /// The plan index whose lookup or download is running on this async flow. WHY: the catalog source is shared by
    /// the parallel downloads and its wait doesn't know which item asked; each item's work sets this at its
    /// start, so <see cref="CatalogBusyWait"/> can name the item.
    /// </summary>
    private static readonly AsyncLocal<int> _catalogItem = new();

    /// <summary>The plan index whose catalog lookup or download runs on this async flow (see <c>_catalogItem</c>).</summary>
    internal static int CurrentCatalogItem => _catalogItem.Value;

    public static Task<UpdateOutcome> RunAsync(
        IReadOnlyList<DeviceUpdateCheck> plan,
        TargetPlatform platform,
        HistoryFile history,
        UpdateOptions options,
        IProgress<UpdateEvent>? progress,
        Action<string>? log,
        CancellationToken ct) =>
        RunAsync(plan, platform, history, options, progress, log, intelGraphics: false, pack: null, ct);

    /// <summary>
    /// Installs from an Acer driver pack checked with <see cref="AcerPacks.CheckAsync"/>: the plan's offers come from
    /// <paramref name="pack"/>'s check, nothing is downloaded, and each INF is chosen and verified again from the
    /// unpacked pack for the device as it is right before its install. The caller disposes the pack afterwards.
    /// </summary>
    public static Task<UpdateOutcome> RunAsync(
        IReadOnlyList<DeviceUpdateCheck> plan,
        AcerPackCheck pack,
        TargetPlatform platform,
        HistoryFile history,
        UpdateOptions options,
        IProgress<UpdateEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        if (plan?.Any(p => p.Best?.Candidate is not { Source: AcerCatalog.SourceName } c || c.Id != pack.Pack.Id) == true)
        {
            throw new ArgumentException("Every planned offer must come from this Acer driver pack.", nameof(plan));
        }

        return RunAsync(plan!, platform, history, options, progress, log, intelGraphics: false, pack, ct);
    }

    /// <summary>
    /// Installs from an offline folder checked with <see cref="OfflineDrivers.Check"/>: nothing is downloaded. Each
    /// package is copied from the folder into the admin-only work folder, its files must match the folder's manifest,
    /// and it is verified again for the device as it is right before its install. Revocation is skipped only when its
    /// servers can't be reached (the PC has no internet); the PC that downloaded the package checked it with revocation.
    /// </summary>
    public static Task<UpdateOutcome> RunAsync(
        IReadOnlyList<DeviceUpdateCheck> plan,
        OfflineCheck offline,
        TargetPlatform platform,
        HistoryFile history,
        UpdateOptions options,
        IProgress<UpdateEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(offline);
        if (plan?.Any(p => p.Best?.Candidate is not { } c || !offline.Packages.ContainsKey(c)) == true)
        {
            throw new ArgumentException("Every planned offer must come from this offline folder's check.", nameof(plan));
        }

        var folder = new FolderPackages(
            (f, token) => OfflineDrivers.CopyToWorkAsync(offline, f.Item, f.Index, f.Count, f.Offer, f.Source, f.RunDir, f.Progress, token),
            (fetched, device, token) => (OfflineDrivers.Prepare(offline, fetched, device, platform, token, out string? notAnUpdate), notAnUpdate));
        return RunAsync(plan!, platform, history, options, progress, log, intelGraphics: false, pack: null, ct, folder);
    }

    /// <summary>
    /// Restores from a driver backup checked with <see cref="ReinstallBackup.Check"/>: nothing is downloaded. Each
    /// package is copied into the admin-only work folder with its add-ons, must match the backup's manifest, and is
    /// verified for the device as it is right before its install. A maker's driver may take the place of Microsoft's
    /// generic one whatever its version (<see cref="DriverRanker.ReplacesGeneric"/>); otherwise never a downgrade.
    /// </summary>
    public static Task<UpdateOutcome> RunAsync(
        IReadOnlyList<DeviceUpdateCheck> plan,
        BackupCheck backup,
        TargetPlatform platform,
        HistoryFile history,
        UpdateOptions options,
        IProgress<UpdateEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(backup);
        if (plan?.Any(p => p.Best?.Candidate is not { } c || !(backup.Packages.ContainsKey(c) || backup.AddonRestores.ContainsKey(c))) == true)
        {
            throw new ArgumentException("Every planned offer must come from this backup's check.", nameof(plan));
        }

        var folder = new FolderPackages(
            (f, token) => ReinstallBackup.CopyToWorkAsync(backup, f, token),
            (fetched, device, token) => (ReinstallBackup.Prepare(backup, fetched, device, platform, token, out string? notAnUpdate), notAnUpdate));
        return RunAsync(plan!, platform, history, options, progress, log, intelGraphics: false, pack: null, ct, folder);
    }

    /// <param name="intelGraphics">
    /// The plan is an Intel GPU's catalog package from the GPU tab: the GPU guard lets that one GPU through, and the
    /// download gets a vendor GPU package's limits.
    /// </param>
    /// <param name="pack">An unpacked Acer driver pack every offer of the plan comes from; null for downloads.</param>
    /// <param name="folder">The folder every offer of the plan comes from; null for downloads.</param>
    internal static async Task<UpdateOutcome> RunAsync(
        IReadOnlyList<DeviceUpdateCheck> plan,
        TargetPlatform platform,
        HistoryFile history,
        UpdateOptions options,
        IProgress<UpdateEvent>? progress,
        Action<string>? log,
        bool intelGraphics,
        AcerPackCheck? pack,
        CancellationToken ct,
        FolderPackages? folder = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(options);
        var run = SecureDirectory.CreateUnique("work");

        // WHY a linked source: when the installs end early (or throw), the downloads and a pending restore point
        // question must stop too.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // WHY wait here and not in the check: the user asked for this install, so waiting until the catalog answers again
        // is better than failing the item.
        using var catalog = new MicrosoftUpdateCatalogSource(ResponseCache.Default("microsoft-catalog"), CatalogPace.Shared, log, (wait, token) =>
        {
            progress?.Report(new CatalogBusyWait(_catalogItem.Value, wait));
            return Task.Delay(wait, token);
        });

        // WHY bigger limits for Intel graphics: their catalog CABs are 500-760 MB (2026-12-02) and unpack to more than
        // that, close to the 1 GiB a normal driver package may have.
        using var downloader = intelGraphics
            ? new PackageDownloader(MicrosoftUpdateCatalogSource.DownloadHosts, maxBytes: PackageDownloader.VendorMaxBytes, totalTimeout: GpuInstallerDownload.TotalTimeout, reserveBytes: GpuInstallerDownload.ReserveBytes)
            : new PackageDownloader(MicrosoftUpdateCatalogSource.DownloadHosts);
        // WHY one downloader per PC maker: each may only fetch from its own maker's hosts. None for a
        // folder: nothing is downloaded, and its manifest's source names are not trusted to be known ones.
        var oemDownloaders = folder is not null
            ? []
            : plan.Select(p => p.Best!.Candidate).Where(c => c.Download is not null).Select(c => c.Source).Distinct()
                .ToDictionary(s => s, s => new PackageDownloader(OemCatalogs.Hosts(s)));
        var files = new RunFiles();
        DownloadRun<Fetched>? downloads = null;
        Task<RestorePointStep>? restore = null;
        try
        {
            // WHY begun first: it can take a while, and it must exist before the first install; the downloads run
            // meanwhile.
            var firstVerified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            restore = plan.Count == 0 ? Task.FromResult(new RestorePointStep(null)) : RunRestorePoint.BeginAsync(options, intelGraphics ? "graphics driver update" : "driver updates", firstVerified.Task, progress, stop.Token);
            downloads = ParallelDownloads.Start(
                plan,
                options.MaxParallelDownloads,
                // WHY no lookup or download with a pack or a folder: the package is already here; each item
                // only points at it. The history source is the same as for a download, so a maker package that kept
                // the current driver is not offered again either way.
                (item, index, token) => pack is null && folder is null
                    ? LookupAsync(catalog, item, index, platform, token)
                    : Task.FromResult(new Lookup(item.Best!, Guid.Empty, MakerRefusal.HistorySource(item.Best!.Candidate))),
                // WHY no download for AMD's chipset package: the check already unpacked it into its admin-only cache.
                (item, index, found, token) => folder is not null
                    ? folder.Copy(new FolderItem(item, index, plan.Count, found.Offer, found.Source, run.FullName, progress), token)
                    : pack is null && !AmdChipset.IsFrom(found.Offer.Candidate)
                    ? DownloadAsync(catalog, found.Offer.Candidate.Download is null ? downloader : oemDownloaders[found.Offer.Candidate.Source], item, index, plan.Count, found, files, run.FullName, progress, token)
                    : Task.FromResult(new Fetched(found.Offer, pack?.Folder ?? "", found.Source)),
                stop.Token);
            return await InstallAsync(plan, downloads, restore, firstVerified, history, progress, intelGraphics, InstallCalls.Windows(platform, pack, folder), ct).ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);

            // WHY wait: downloads may still be writing into the work folder, and a restore point this run began has
            // to be closed once nothing more gets installed.
            if (downloads is not null)
            {
                await downloads.Completion.ConfigureAwait(false);
            }

            if (restore is not null && !await RunRestorePoint.EndAsync(restore).ConfigureAwait(false))
            {
                progress?.Report(new RestorePointNotClosed());
            }

            foreach (var oem in oemDownloaders.Values)
            {
                oem.Dispose();
            }

            // The installed packages are in the DriverStore now; the downloads are no longer needed.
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

    internal static async Task<Lookup> LookupAsync(MicrosoftUpdateCatalogSource catalog, DeviceUpdateCheck item, int index, TargetPlatform platform, CancellationToken ct)
    {
        _catalogItem.Value = index;
        var candidate = item.Best!.Candidate;
        if (candidate.Download is not null || AmdChipset.IsFrom(candidate))
        {
            // The PC maker's catalog named the file and its hash itself, or AMD's chipset package is already unpacked;
            // nothing to look up.
            return new Lookup(item.Best, Guid.Empty, MakerRefusal.HistorySource(candidate));
        }

        var (offer, updateId) = await CatalogPackageAsync(catalog, item, platform, ct).ConfigureAwait(false);
        return new Lookup(offer, updateId, $"{MicrosoftUpdateCatalogSource.SourceName} {updateId}");
    }

    internal static async Task<Fetched> DownloadAsync(
        MicrosoftUpdateCatalogSource catalog,
        PackageDownloader downloader,
        DeviceUpdateCheck item,
        int index,
        int count,
        Lookup found,
        RunFiles files,
        string runDir,
        IProgress<UpdateEvent>? progress,
        CancellationToken ct)
    {
        _catalogItem.Value = index;
        progress?.Report(new DownloadStarted(index, count, item.Device));
        string dir = Directory.CreateDirectory(Path.Combine(runDir, (index + 1).ToString(CultureInfo.InvariantCulture))).FullName;

        // WHY asked here and not in the lookup: the address is taken from Microsoft's live answer, right before the file.
        var download = found.Offer.Candidate.Download ?? await catalog.GetDownloadAsync(found.UpdateId, ct).ConfigureAwait(false);
        var bytes = progress is null ? null : new InlineProgress<DownloadProgress>(p => progress.Report(new DownloadProgressed(index, p)));
        var (cab, shared) = await files.GetAsync(download, () => downloader.DownloadAsync(download, dir, ct, bytes)).ConfigureAwait(false);
        progress?.Report(new DownloadFinished(index, download, new FileInfo(cab).Length, shared));
        return new Fetched(found.Offer, cab, found.Source) { Folder = dir };
    }

    /// <summary>
    /// The install half of a run: in plan order, waits for each download, verifies the package against the device as
    /// it is now, waits for the restore point, backs up and installs. Every planned item ends in one history entry.
    /// </summary>
    internal static async Task<UpdateOutcome> InstallAsync(
        IReadOnlyList<DeviceUpdateCheck> plan,
        DownloadRun<Fetched> downloads,
        Task<RestorePointStep> restore,
        TaskCompletionSource firstVerified,
        HistoryFile history,
        IProgress<UpdateEvent>? progress,
        bool intelGraphics,
        InstallCalls calls,
        CancellationToken ct)
    {
        var thisRun = new List<HistoryEntry>();

        // An add-on of the driver being installed asked for a restart; its entry takes it over.
        bool addonRestart = false;

        void Record(int index, HistoryEntry entry)
        {
            if (addonRestart && entry.Result != InstallResult.RebootRequired)
            {
                entry = entry with { RestartNeeded = true };
            }

            addonRestart = false;
            history.Add(entry);
            thisRun.Add(entry);
            progress?.Report(new EntryRecorded(index, entry));
        }

        UpdateOutcome StopHere(int from, UpdateStop stop, string reason, RestorePointHandle? point, RestorePointStep? step = null)
        {
            for (int i = from; i < plan.Count; i++)
            {
                var item = plan[i];

                // WHY the download's own error first: a package that already failed (bad hash, not in the catalog)
                // must say so, not "cancelled".
                string message = downloads.Items[i] is { IsFaulted: true } failed ? FailureMessage(failed.Exception!.InnerException!) : reason;
                Record(i, Entry(history, item.Device, item.Best!, item.Best!.Candidate.Source, null, InstallResult.Failed, message, point, addon: item.AddonNames));
            }

            return new UpdateOutcome(thisRun, stop, step?.Result, step?.Error);
        }

        UpdateOutcome RestoreStop(int from, RestorePointStep step) => step.Stop == UpdateStop.Cancelled
            ? StopHere(from, UpdateStop.Cancelled, CancelledReason, null)
            : StopHere(from, UpdateStop.NoRestorePoint, NoRestorePointReason, null, step);

        RestorePointHandle? point = null;
        bool restoreReady = false;
        for (int i = 0; i < plan.Count; i++)
        {
            var item = plan[i];
            Fetched fetched;
            try
            {
                // WHY watch the restore point while waiting: if it fails, the run stops now, not after a download.
                var itemTask = downloads.Items[i];
                if (!restoreReady && !restore.IsCompleted)
                {
                    await Task.WhenAny(itemTask, restore).WaitAsync(ct).ConfigureAwait(false);
                }

                if (!restoreReady && restore.IsCompleted)
                {
                    var step = await restore.ConfigureAwait(false);
                    if (step.Stop is not null)
                    {
                        return RestoreStop(i, step);
                    }

                    (point, restoreReady) = (step.Handle, true);
                }

                fetched = await itemTask.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return StopHere(i, UpdateStop.Cancelled, CancelledReason, point);
            }
            catch (Exception ex)
            {
                // WHY every exception: drivers may already be installed by now, so one item's failure must not end
                // the run halfway; it gets its own history entry and the rest go on.
                Record(i, Entry(history, item.Device, item.Best!, item.Best!.Candidate.Source, null, InstallResult.Failed, FailureMessage(ex), point, addon: item.AddonNames));
                continue;
            }

            // WHY here and not inside an install: a PnP install can't be stopped halfway, so cancelling takes effect
            // between packages.
            if (ct.IsCancellationRequested)
            {
                return StopHere(i, UpdateStop.Cancelled, CancelledReason, point);
            }

            progress?.Report(new VerifyStarted(i));
            if (Verify(i, item, fetched) is not { } ready)
            {
                // WHY check here: Stop while a maker's package was unpacking ends Verify with this item recorded as
                // cancelled; the rest must stop too, also when this was the last item.
                if (ct.IsCancellationRequested)
                {
                    return StopHere(i + 1, UpdateStop.Cancelled, CancelledReason, point);
                }

                continue;
            }

            // WHY Microsoft's WHQL signer for every package: whatever the source (catalog, PC maker, Acer pack, AMD's
            // chipset package), the INF that goes in must be covered by a catalog Microsoft signed; a maker's own
            // installer signature is checked on top of that before unpacking.
            progress?.Report(new PackageVerified(i, Path.GetFileName(ready.Package.InfPath), ExpectedSigner.MicrosoftWhql.CommonName));
            firstVerified.TrySetResult();

            try
            {
                if (!restoreReady)
                {
                    var step = await restore.WaitAsync(ct).ConfigureAwait(false);
                    if (step.Stop is not null)
                    {
                        return RestoreStop(i, step);
                    }

                    (point, restoreReady) = (step.Handle, true);
                }

                if (InstallPlan.WaitsForAllDownloads(item.Device.ClassName) && !downloads.Completion.IsCompleted)
                {
                    progress?.Report(new WaitingForDownloads(i));
                    await downloads.Completion.WaitAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return StopHere(i, UpdateStop.Cancelled, CancelledReason, point);
            }

            // WHY again: verifying a big package takes seconds, and Stop promises that only an install already
            // running finishes.
            if (ct.IsCancellationRequested)
            {
                return StopHere(i, UpdateStop.Cancelled, CancelledReason, point);
            }

            InstallOne(i, ready.Check, ready.Package, ready.Source);
        }

        return new UpdateOutcome(thisRun, UpdateStop.Completed);

        // An OperationCanceledException here is a timeout inside the lookup or download, not the user.
        static string FailureMessage(Exception ex) => ex is OperationCanceledException ? "the download timed out" : ex.Message;

        // A verified package for the device as it is now, or null after recording why not.
        (DeviceUpdateCheck Check, VerifiedPackage Package, string Source)? Verify(int index, DeviceUpdateCheck item, Fetched fetched)
        {
            void Fail(string message) => Record(index, Entry(history, item.Device, fetched.Offer, fetched.Source, null, InstallResult.Failed, message, point, addon: item.AddonNames));

            try
            {
                // WHY a fresh scan: the package must still fit the device as it is now, not as it was at check time
                // (an earlier install in this run may have changed it, too).
                var now = calls.Scan().ToDictionary(d => d.InstanceId, StringComparer.OrdinalIgnoreCase);
                if (!now.TryGetValue(item.Device.InstanceId, out var device))
                {
                    Fail("the device is no longer present");
                    return null;
                }

                // WHY a second guard: the check already leaves GPUs out, but a GPU must never get an INF-only driver
                // whatever list reaches the updater. The one exception is an Intel GPU from the GPU tab: Intel's
                // graphics driver comes from the catalog, and only as the GPU tab's own run.
                bool allowedGpu = intelGraphics && GpuDevices.From(device) is { Vendor: GpuVendor.Intel };
                if (GpuDevices.IsGpu(device) && !allowedGpu)
                {
                    Fail("graphics cards are updated only with their vendor's package, not with a Windows driver package");
                    return null;
                }

                if (GpuPackageComponents.Find(now.Values).Any(d => string.Equals(d.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase)))
                {
                    Fail("this device belongs to a graphics card's driver package and is not updated on its own");
                    return null;
                }

                var (package, notAnUpdate) = calls.Prepare(fetched, device, ct);
                if (package is null)
                {
                    // WHY not a failure: nothing is wrong with the package; either the device's driver is already as new, or
                    // the package has no driver of its own for it (the reason says which).
                    Record(index, Entry(history, device, fetched.Offer, fetched.Source, null, InstallResult.KeptCurrent, notAnUpdate, point));
                    return null;
                }

                // WHY not for add-ons: see UpdatePlanner.Plan.
                if (package.Extensions.Count == 0 && UpdatePlanner.SharedIdError(device, package.Offer.MatchedId, now.Values) is { } shared)
                {
                    Fail(shared);
                    return null;
                }

                return (item with { Device = device }, package, fetched.Source);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Unpacking a maker's package stopped halfway; the loop stops the rest of the run.
                Fail(CancelledReason);
                return null;
            }
            catch (Exception ex)
            {
                // WHY every exception: same as for the downloads, one bad package must not end the run halfway.
                Fail(ex.Message);
                return null;
            }
        }

        void InstallOne(int index, DeviceUpdateCheck check, VerifiedPackage package, string source)
        {
            var device = check.Device;
            progress?.Report(new InstallStarted(index, plan.Count, device, package.Offer.Candidate.Version, check.AddonNames));
            if (package.Extensions.Count > 0)
            {
                InstallExtensions(index, check, package, source);
                return;
            }

            string entryId = history.Current.NewId(DateTimeOffset.Now);
            string? backup;
            try
            {
                backup = calls.Backup(device, entryId);
                history.BeginInstall(Entry(history, device, package.Offer, source, backup, InstallResult.Failed, null, point, entryId));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                // WHY skip: without a backup there would be no way back for this device.
                Record(index, Entry(history, device, package.Offer, source, null, InstallResult.Failed, $"backup failed, not installed: {ex.Message}", point));
                return;
            }

            // WHY before the driver: Windows applies the extension INFs and components it finds in the driver store while
            // it installs the device. WHY a failure here doesn't stop the install: the driver works without its add-ons.
            var notStaged = StageAddons(index, package);
            var attempt = calls.Update(package.Offer.MatchedId, package.InfPath);
            Device? after;
            try
            {
                after = calls.Scan().FirstOrDefault(d => string.Equals(d.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase));
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // WHY keep the backup in the entry: Windows may have installed the driver, and the way back must stay.
                Record(index, Entry(history, device, package.Offer, source, backup, InstallResult.Failed, $"the device could not be checked after the install: {ex.Message}", point, entryId));
                return;
            }

            var (result, message) = InfResult(attempt, package.Offer.Candidate.Version, after);
            if (result == InstallResult.Installed)
            {
                message = GpuUpdater.ProblemAfterInstall(device, after);
            }

            if (attempt.Outcome == InstallOutcome.NotBetter)
            {
                // WHY: the device keeps its driver, so nothing else would apply the add-ons that are in the store now, and
                // the next restore would offer the same driver again, not them.
                foreach (var (inf, offer) in package.DriverExtensions)
                {
                    var (addon, why) = InstallExtension(device, inf, offer);
                    if (addon is InstallResult.Installed or InstallResult.RebootRequired)
                    {
                        notStaged.Add($"its add-on {Path.GetFileName(inf)} was installed" + (addon == InstallResult.RebootRequired ? ", restart Windows to finish" : ""));
                    }

                    if (why is not null && why != HasAddon)
                    {
                        notStaged.Add($"{Path.GetFileName(inf)}: {why}");
                    }
                }
            }

            string offered = check.Best!.Candidate.Version.ToString();
            Record(index, Entry(history, device, package.Offer, source, backup, result, WithNotes(message, notStaged), point, entryId) with
            {
                OfferedVersion = offered == package.Offer.Candidate.Version.ToString() ? null : offered,
            });
        }

        static string? WithNotes(string? message, List<string> notes) =>
            notes.Count == 0 ? message : string.Join("; ", notes.Prepend(message).OfType<string>());

        // Puts the add-ons into the driver store; returns what went wrong.
        List<string> StageAddons(int index, VerifiedPackage package)
        {
            var problems = new List<string>();
            foreach (var (inf, reason) in package.UnusableAddons)
            {
                progress?.Report(new AddonStaged(index, inf, reason));
                problems.Add($"the add-on {inf} was not restored: {reason}");
            }

            foreach (string addon in package.AddonInfs)
            {
                string? error = calls.Stage(addon);
                progress?.Report(new AddonStaged(index, Path.GetFileName(addon), error));
                if (error is not null)
                {
                    problems.Add($"Windows did not accept the add-on {Path.GetFileName(addon)}: {error}");
                }
            }

            return problems;
        }

        // Extension INFs on top of a driver that stays. WHY no driver backup: the driver does not change, and the restore
        // point undoes the rest.
        void InstallExtensions(int index, DeviceUpdateCheck check, VerifiedPackage package, string source)
        {
            // WHY the components first: an extension INF can create them, and Windows then looks for their drivers.
            var problems = StageAddons(index, package);
            var results = new List<InstallResult>();
            foreach (var (inf, offer) in package.Extensions)
            {
                var (result, message) = InstallExtension(check.Device, inf, offer);
                results.Add(result);
                if (message is not null)
                {
                    problems.Add($"{Path.GetFileName(inf)}: {message}");
                }
            }

            // WHY the worst one: an entry that says "installed" must not hide an add-on that is still missing.
            var worst = package.Extensions.Count < check.MissingAddons.Count || results.Contains(InstallResult.Failed) ? InstallResult.Failed
                : results.Contains(InstallResult.RebootRequired) ? InstallResult.RebootRequired
                : results.Contains(InstallResult.Installed) ? InstallResult.Installed
                : InstallResult.KeptCurrent;
            if (worst == InstallResult.Failed && results.Contains(InstallResult.RebootRequired))
            {
                problems.Add("restart Windows to finish the add-on that was installed");
            }

            Record(index, Entry(history, check.Device, package.Offer, source, null, worst, WithNotes(null, problems), point, addon: check.AddonNames));
        }

        // One extension INF, also onto other devices it fits: Windows offers no call for a single device.
        (InstallResult Result, string? Message) InstallExtension(Device device, string inf, DriverOffer offer)
        {
            if (ScanAgain() is not { } before)
            {
                return (InstallResult.Failed, "not installed: the devices could not be read");
            }

            bool Planned(Device d) => plan.Any(p => string.Equals(p.Device.InstanceId, d.InstanceId, StringComparison.OrdinalIgnoreCase));

            // WHY refused: storage controllers are only changed when the user picks them by hand.
            if (MissingAddons.StorageControllersChangedBy(offer, device, before).FirstOrDefault(d => !Planned(d)) is { } storage)
            {
                return (InstallResult.Failed, $"not installed: it would also change the storage controller {storage.DisplayName}, which was not selected");
            }

            var attempt = calls.InstallExtension(offer, inf);
            addonRestart |= attempt.Outcome == InstallOutcome.Installed && attempt.RebootRequired;
            var after = attempt.Outcome == InstallOutcome.Installed ? ScanAgain() : null;
            var (result, message) = ExtensionResult(attempt, offer, device.InstanceId, before, after, calls.RecordsAddons);
            var others = (after ?? []).Where(d => !Planned(d) && GotNow(before, d, offer)).Select(d => d.DisplayName).ToList();
            return others.Count == 0 ? (result, message) : (result, WithNotes(message, [$"Windows also added it to {string.Join(", ", others)}"]));
        }

        IReadOnlyList<Device>? ScanAgain()
        {
            try
            {
                return calls.Scan();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }
    }

    /// <summary>The result of installing one extension INF, from Windows' answer and the devices afterwards.</summary>
    /// <param name="before">The devices right before the install.</param>
    /// <param name="after">The devices after the install, or null when they could not be read.</param>
    /// <param name="recorded">See <see cref="MissingAddons.AreRecorded"/>.</param>
    internal static (InstallResult Result, string? Message) ExtensionResult(
        InstallAttempt attempt,
        DriverOffer offer,
        string instanceId,
        IReadOnlyList<Device> before,
        IReadOnlyList<Device>? after,
        Func<IReadOnlyList<Device>, bool> recorded) => attempt.Outcome switch
        {
            InstallOutcome.Installed when attempt.RebootRequired => (InstallResult.RebootRequired, null),
            InstallOutcome.Installed when after is null => (InstallResult.Failed, "the device could not be checked after the install"),

            // WHY said: without a record (Windows 10) nothing shows whether the device really uses it.
            InstallOutcome.Installed when !recorded(after) =>
                (InstallResult.Installed, "this Windows lists no applied add-ons, so the result could not be checked"),

            InstallOutcome.Installed when after.Any(d => IsDevice(d, instanceId) && GotNow(before, d, offer)) => (InstallResult.Installed, null),

            // WHY: success only means that some device got it. When another one did, Windows passed this one over because
            // it has the add-on already.
            InstallOutcome.Installed when after.Any(d => IsDevice(d, instanceId) && d.ExtensionConfigurations.Any(r => MissingAddons.Names(r, offer.Candidate)))
                && after.Any(d => GotNow(before, d, offer)) => (InstallResult.KeptCurrent, HasAddon),
            InstallOutcome.Installed => (InstallResult.Failed, "Windows reported success, but the device does not have the add-on"),
            InstallOutcome.NotBetter => (InstallResult.KeptCurrent, HasAddon),
            InstallOutcome.NoDevice => (InstallResult.Failed, "the device is no longer present"),
            _ => (InstallResult.Failed, attempt.Error),
        };

    private const string HasAddon = "Windows already has this add-on or a newer one";

    private static bool IsDevice(Device device, string instanceId) => string.Equals(device.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the device has a record of the extension that it did not have before. WHY only a new one counts: a maker
    /// may ship several extension INFs with the same ID and version, and the record does not say which one it is.
    /// </summary>
    private static bool GotNow(IReadOnlyList<Device> before, Device device, DriverOffer offer)
    {
        var old = before.FirstOrDefault(d => string.Equals(d.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase));
        return device.ExtensionConfigurations
            .Except(old?.ExtensionConfigurations ?? [], StringComparer.OrdinalIgnoreCase)
            .Any(record => MissingAddons.Names(record, offer.Candidate));
    }

    /// <summary>The history result of a PnP install of <paramref name="version"/>, from Windows' answer and the device afterwards.</summary>
    internal static (InstallResult Result, string? Message) InfResult(InstallAttempt attempt, DriverVersion version, Device? after)
    {
        bool active = DriverVersion.ParseOrNull(after?.Driver?.Version) == version;
        return attempt.Outcome switch
        {
            InstallOutcome.Installed when active && !attempt.RebootRequired => (InstallResult.Installed, null),
            InstallOutcome.Installed when attempt.RebootRequired => (InstallResult.RebootRequired, RestartReason),
            InstallOutcome.Installed => (InstallResult.Failed, $"{HistoryEntry.StillOldDriver} {after?.Driver?.Version ?? "no driver"}"),
            InstallOutcome.NotBetter => (InstallResult.KeptCurrent, "Windows ranked the new driver as not better and kept the current one"),
            InstallOutcome.NoDevice => (InstallResult.Failed, "the device is no longer present"),
            _ => (InstallResult.Failed, attempt.Error),
        };
    }

    /// <summary>The verified package of a download for the device as it is now; see <see cref="InstallCalls.Prepare"/>.</summary>
    private static (VerifiedPackage? Package, string? NotAnUpdate) PreparePackage(Fetched fetched, Device device, TargetPlatform platform, AcerPackCheck? pack, CancellationToken ct)
    {
        string? notAnUpdate;
        if (pack is not null)
        {
            // WHY chosen again: the device may have changed since the pack was checked (an earlier install of this run).
            return (OemPackage.Choose(pack.Folder, pack.Files, pack.Infs, pack.Unreadable, device, fetched.Offer, platform, ct, out notAnUpdate), notAnUpdate);
        }

        if (AmdChipset.IsFrom(fetched.Offer.Candidate))
        {
            // WHY read and chosen again: the device may have changed since the check (an earlier install of this run),
            // and a newer check may have replaced the revision in the cache.
            var amd = AmdChipset.Load(Version.Parse(fetched.Offer.Candidate.Id), fetched.Offer.Candidate.Date, platform);
            return (OemPackage.Choose(amd.Folder, amd.Files, amd.Infs, amd.Unreadable, device, fetched.Offer, platform, ct, out notAnUpdate), notAnUpdate);
        }

        string packageDir = fetched.CreatePackageFolder();
        if (fetched.Offer.Candidate.Download is null)
        {
            return (PackageVerifier.Verify(fetched.Cab, packageDir, device, fetched.Offer, platform, ExpectedSigner.MicrosoftWhql), null);
        }

        return (OemPackage.Prepare(fetched.Cab, packageDir, device, fetched.Offer, platform, ct, out notAnUpdate), notAnUpdate);
    }

    /// <summary>
    /// The catalog update to download for an offer. A Windows Update offer has no download URL (WUA leaves it out
    /// for drivers), so the same driver is looked up in the catalog by its hardware ID and exact version, and the
    /// catalog's package is ranked again against the device.
    /// </summary>
    private static async Task<(DriverOffer Offer, Guid UpdateId)> CatalogPackageAsync(
        MicrosoftUpdateCatalogSource catalog, DeviceUpdateCheck item, TargetPlatform platform, CancellationToken ct)
    {
        var offer = item.Best!;
        if (offer.Candidate.Source == MicrosoftUpdateCatalogSource.SourceName)
        {
            return (offer, Guid.Parse(offer.Candidate.Id));
        }

        if (offer.Candidate.Source != WindowsUpdateSource.SourceName)
        {
            throw new SourceException($"Downloads from {offer.Candidate.Source} are not supported yet.");
        }

        var exact = await catalog.FindExactAsync(offer.MatchedId, offer.Candidate.Version, platform, ct).ConfigureAwait(false)
            ?? throw new SourceException($"The Windows Update driver {offer.Candidate.Version} is not in the Microsoft Update Catalog, so DYDUŚ can't download it.");
        var recheck = DriverRanker.Check(item.Device, platform, [exact]).Best
            ?? throw new SourceException("The catalog package for this Windows Update driver is not an update for the device.");
        return (recheck, Guid.Parse(exact.Id));
    }

    internal static HistoryEntry Entry(
        HistoryFile history,
        Device device,
        DriverOffer offer,
        string source,
        string? backup,
        InstallResult result,
        string? message,
        RestorePointHandle? restorePoint,
        string? id = null,
        string? addon = null) => new(
        id ?? history.Current.NewId(DateTimeOffset.Now),
        DateTimeOffset.Now,
        device.InstanceId,
        device.DisplayName,
        offer.MatchedId,
        DriverOf(device),
        addon is null ? new HistoryDriver(offer.Candidate.Version.ToString(), offer.Candidate.Date, offer.Candidate.Provider, null) : DriverOf(device),
        backup,
        source,
        result,
        message,
        restorePoint?.SequenceNumber,
        addon,
        Kind: device.Driver is null && PackageNames.KindOf(offer.Candidate) is not DeviceKind.Other and var kind ? kind.ToString() : null);

    private static HistoryDriver DriverOf(Device device) =>
        new(device.Driver?.Version, device.Driver?.Date, device.Driver?.Provider, device.Driver?.InfPath);

    /// <summary>
    /// Passes reports straight on. WHY not <see cref="Progress{T}"/>: that one posts to the thread pool, so byte
    /// counts could arrive after the "download finished" event; the caller's own progress object does the posting.
    /// </summary>
    internal sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
