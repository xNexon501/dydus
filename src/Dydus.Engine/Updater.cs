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

/// <summary>The Microsoft Update Catalog is asked for the item's package and its address.</summary>
public sealed record LookupStarted(int Index) : UpdateEvent;

/// <summary>The file is known, <paramref name="Bytes"/> long as its source says; it is downloaded as soon as there is a free place.</summary>
public sealed record DownloadQueued(int Index, long? Bytes) : UpdateEvent;

/// <summary>Another item of the run is downloading the same file; this one waits for it.</summary>
public sealed record DownloadJoined(int Index) : UpdateEvent;

public sealed record VerifyStarted(int Index) : UpdateEvent;

/// <summary>
/// Every check passed: <paramref name="File"/> (the INF, or a vendor's installer) is signed by
/// <paramref name="Signer"/> and fits the device as it is now. The install comes next.
/// </summary>
public sealed record PackageVerified(int Index, string File, string Signer) : UpdateEvent;

/// <summary>
/// The download or the check of the package ended with <paramref name="Reason"/>, so it does not go in. WHY not left to the
/// item's history entry: that one comes when it is its turn, minutes later when a long install runs.
/// </summary>
public sealed record NotGoingIn(int Index, string Reason) : UpdateEvent;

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

/// <summary>The user is asked what to do without System Restore.</summary>
public sealed record RestorePointAsked : UpdateEvent;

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

/// <summary>The graphics card in row <paramref name="Index"/> is done, with its options.</summary>
public sealed record CardFinished(int Index) : UpdateEvent;

/// <summary>Everything else is in, and these items' devices are not there: Windows gets a few more seconds to make them anew.</summary>
public sealed record WaitingForDevices(IReadOnlyList<int> Indices) : UpdateEvent;

/// <summary>The planned drivers are in; the run looks for devices that appeared or changed through them.</summary>
public sealed record LookingForMore : UpdateEvent;

public sealed record LookingFailed(string Error) : UpdateEvent;

/// <summary>Drivers the run found at its end and goes on with (none: it ends); the first one is row <paramref name="FirstIndex"/>.</summary>
public sealed record MoreFound(int FirstIndex, IReadOnlyList<DeviceUpdateCheck> Items) : UpdateEvent;

/// <summary>
/// A history entry was saved: one per planned item, whatever happened to it. A graphics card can have more (its audio
/// driver, its options); those have row numbers after all the others.
/// </summary>
public sealed record EntryRecorded(int Index, HistoryEntry Entry) : UpdateEvent;

/// <summary>What Windows wrote in its own install log about a driver that did not go in (<see cref="Dydus.Core.Logging.WindowsInstallLog"/>).</summary>
public sealed record WindowsLogged(int Index, string Text) : UpdateEvent;

/// <summary>Nothing more goes in. The restore point is closed and the downloads are deleted, which takes a moment.</summary>
public sealed record RunEnding : UpdateEvent;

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
    int MaxParallelDownloads = 6);

/// <summary>A graphics card to install, with the advanced options chosen for it (<see cref="GpuOptions"/>).</summary>
/// <param name="Check">A check with an update (<see cref="GpuCheck.HasUpdate"/>).</param>
public sealed record CardPlan(GpuCheck Check, IReadOnlyList<GpuOption> Options);

/// <param name="Entries">This run's history entries, in plan order.</param>
/// <param name="RestorePointResult">Set when <see cref="UpdateStop.NoRestorePoint"/>.</param>
public sealed record UpdateOutcome(
    IReadOnlyList<HistoryEntry> Entries,
    UpdateStop Stop,
    RestorePointResult? RestorePointResult = null,
    string? RestorePointError = null)
{
    /// <summary>The devices the run looked up at its end, as they were found then; newer than the check's results.</summary>
    public IReadOnlyList<DeviceResult> LookedUp { get; init; } = [];

    public bool AllSucceeded => Entries.All(e => e.Result is InstallResult.Installed or InstallResult.RebootRequired or InstallResult.KeptCurrent or InstallResult.RolledBack);

    public bool RebootRequired => Entries.Any(e => e is { Result: InstallResult.RebootRequired } or { RestartNeeded: true }
        or { Result: InstallResult.RolledBack, Message: Updater.RestartReason });
}

/// <summary>
/// Runs an update: begins one restore point, downloads and checks the packages side by side, and installs them one at a
/// time (backup first, history entry after each), graphics cards too (<see cref="InstallLoop"/>). Needs an elevated process, <see cref="RestorePoint.InitializeComSecurity"/> called before any COM use, and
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

        /// <summary>
        /// Creates the folder this item's package is unpacked into. WHY a new one each time: a device that changed since
        /// the package was checked has it checked again, and that needs an empty folder.
        /// </summary>
        public string CreatePackageFolder()
        {
            string folder = Path.Combine(Folder ?? Path.GetDirectoryName(Cab)!, "package");
            for (int i = 2; Directory.Exists(folder); i++)
            {
                folder = Path.Combine(Path.GetDirectoryName(folder)!, string.Create(CultureInfo.InvariantCulture, $"package{i}"));
            }

            return Directory.CreateDirectory(folder).FullName;
        }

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
    /// <param name="Find">Reads one device; null when it is not there.</param>
    /// <param name="WaitForInstalls">Waits until Windows has no device installs of its own pending.</param>
    /// <param name="RecordsAddons">See <see cref="MissingAddons.AreRecorded"/>.</param>
    internal sealed record InstallCalls(
        Func<IReadOnlyList<Device>> Scan,
        Func<string, Device?> Find,
        Action WaitForInstalls,
        Func<Fetched, Device, CancellationToken, (VerifiedPackage? Package, string? NotAnUpdate)> Prepare,
        Func<Device, string, string?> Backup,
        Func<string, string?> Stage,
        Func<string, string, IReadOnlyList<Device>, InstallAttempt> Update,
        Func<DriverOffer, string, InstallAttempt> InstallExtension,
        Func<IReadOnlyList<Device>, bool> RecordsAddons)
    {
        /// <summary>How many packages are unpacked and checked at the same time. WHY not more: an install runs next to them.</summary>
        public int ParallelChecks { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

        /// <summary>How long a device that is gone at the end of the run may take to come back.</summary>
        public TimeSpan MissingWait { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>See <see cref="WindowsInstallLogFile.Watch()"/>.</summary>
        public Func<Func<string>> WatchWindowsLog { get; init; } = () => () => "";

        public static InstallCalls Windows(TargetPlatform platform, AcerPackCheck? pack, FolderPackages? folder = null) => new(
            DeviceScanner.Scan,
            DeviceScanner.Find,
            DeviceActions.WaitForInstalls,
            (fetched, device, ct) => folder?.Prepare(fetched, device, ct) ?? PreparePackage(fetched, device, platform, pack, ct),
            DriverBackup.Backup,
            DriverInstaller.Stage,
            DriverInstaller.Update,
            DriverInstaller.InstallExtension,
            devices => MissingAddons.AreRecorded(devices, platform))
        {
            WatchWindowsLog = WindowsInstallLogFile.Watch,
        };
    }

    /// <summary>
    /// Packages that come from a folder the user picked instead of a download: a PC without internet's folder
    /// (<see cref="OfflineDrivers"/>) or a driver backup (<see cref="ReinstallBackup"/>).
    /// </summary>
    /// <param name="Copy">Copies a planned package into the run's work folder and checks its files against the manifest.</param>
    /// <param name="Prepare">See <see cref="InstallCalls.Prepare"/>.</param>
    internal sealed record FolderPackages(
        Func<FolderItem, CancellationToken, Task<Fetched>> Copy,
        Func<Fetched, Device, CancellationToken, (VerifiedPackage? Package, string? NotAnUpdate)> Prepare)
    {
        /// <summary>Copies NVIDIA's or AMD's installer into an admin-only folder and returns its path there; null for a folder without any.</summary>
        public Func<GpuDriverOffer, string, Action<long, long>, CancellationToken, string>? CopyInstaller { get; init; }
    }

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
        RunAsync(plan, [], followUp: null, platform, history, options, progress, log, ct);

    /// <summary>
    /// The whole run of the Drivers tab: the drivers, the graphics cards and, at its end, what <paramref name="followUp"/>
    /// finds, all with one restore point.
    /// </summary>
    /// <param name="cards">Their rows come right after the plan's.</param>
    /// <param name="followUp">What the end of the run needs to look for more; null for a run that ends with its plan.</param>
    public static Task<UpdateOutcome> RunAsync(
        IReadOnlyList<DeviceUpdateCheck> plan,
        IReadOnlyList<CardPlan> cards,
        FollowUp? followUp,
        TargetPlatform platform,
        HistoryFile history,
        UpdateOptions options,
        IProgress<UpdateEvent>? progress,
        Action<string>? log,
        CancellationToken ct) =>
        RunAsync(plan, platform, history, options, progress, log, pack: null, ct, cards: cards, followUp: followUp);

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

        return RunAsync(plan!, platform, history, options, progress, log, pack, ct);
    }

    /// <summary>
    /// Installs from an offline folder checked with <see cref="OfflineDrivers.Check"/>, its graphics cards too: nothing is
    /// downloaded. Each package is copied from the folder into the admin-only work folder, its files must match the folder's manifest,
    /// and it is verified again for the device as it is right before its install. Revocation is skipped only when its
    /// servers can't be reached (the PC has no internet); the PC that downloaded the package checked it with revocation.
    /// </summary>
    /// <param name="cards">Cards of <paramref name="offline"/>; their rows come right after the plan's.</param>
    public static Task<UpdateOutcome> RunAsync(
        IReadOnlyList<DeviceUpdateCheck> plan,
        IReadOnlyList<CardPlan> cards,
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

        if (cards?.Any(c => c.Check.Offer is not { } offer || !offline.Has(offer)) == true)
        {
            throw new ArgumentException("Every graphics card's offer must come from this offline folder's check.", nameof(cards));
        }

        var folder = new FolderPackages(
            (f, token) => OfflineDrivers.CopyToWorkAsync(offline, f.Item, f.Index, f.Count, f.Offer, f.Source, f.RunDir, f.Progress, token),
            (fetched, device, token) => (OfflineDrivers.Prepare(offline, fetched, device, platform, token, out string? notAnUpdate), notAnUpdate))
        {
            CopyInstaller = (offer, work, copied, token) => OfflineCards.CopyToWork(offline.Folder, offline.Installers[offer], work, token, copied),
        };
        return RunAsync(plan!, platform, history, options, progress, log, pack: null, ct, folder, cards);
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
        return RunAsync(plan!, platform, history, options, progress, log, pack: null, ct, folder);
    }

    /// <param name="pack">An unpacked Acer driver pack every offer of the plan comes from; null for downloads.</param>
    /// <param name="folder">The folder every offer of the plan comes from; null for downloads.</param>
    private static async Task<UpdateOutcome> RunAsync(
        IReadOnlyList<DeviceUpdateCheck> plan,
        TargetPlatform platform,
        HistoryFile history,
        UpdateOptions options,
        IProgress<UpdateEvent>? progress,
        Action<string>? log,
        AcerPackCheck? pack,
        CancellationToken ct,
        FolderPackages? folder = null,
        IReadOnlyList<CardPlan>? cards = null,
        FollowUp? followUp = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(options);
        cards ??= [];
        if (cards.Any(c => !c.Check.HasUpdate || c.Check.Channel is null))
        {
            throw new ArgumentException("A graphics card's check offers no update.", nameof(cards));
        }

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

        using var downloaders = new Downloaders();
        using var files = new RunFiles(options.MaxParallelDownloads);

        // WHY only two at a time: they all come from the same stick or disk, and more only slow each other down.
        using var copies = new SemaphoreSlim(2);
        var downloads = new List<Task>();
        var cardInstalls = new List<GpuCardInstall>();
        int count = plan.Count + cards.Count;
        var firstVerified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        DownloadRun<Fetched> Download(IReadOnlyList<DeviceUpdateCheck> items, int firstIndex, bool graphics, string? refused = null)
        {
            var started = ParallelDownloads.Start(
                items,
                async (item, i, token) =>
                {
                    int index = firstIndex + i;
                    if (refused is not null)
                    {
                        throw new SourceException(refused);
                    }

                    if (pack is null && folder is null && item.Best!.Candidate is { Download: null } candidate && !AmdChipset.IsFrom(candidate))
                    {
                        progress?.Report(new LookupStarted(index));
                    }

                    // WHY no lookup or download with a pack or a folder: the package is already here; each item only
                    // points at it. The history source is the same as for a download, so a maker package that kept the
                    // current driver is not offered again either way.
                    var found = pack is null && folder is null
                        ? await LookupAsync(catalog, item, index, platform, token).ConfigureAwait(false)
                        : new Lookup(item.Best!, Guid.Empty, MakerRefusal.HistorySource(item.Best!.Candidate));

                    // WHY no download for AMD's chipset package: the check already unpacked it into its admin-only cache.
                    return folder is not null ? await CopyAsync(new FolderItem(item, index, count, found.Offer, found.Source, run.FullName, progress), token).ConfigureAwait(false)
                        : pack is null && !AmdChipset.IsFrom(found.Offer.Candidate)
                        ? await DownloadAsync(catalog, downloaders.For(found.Offer.Candidate, graphics), item, index, count, found, files, run.FullName, progress, token).ConfigureAwait(false)
                        : new Fetched(found.Offer, pack?.Folder ?? "", found.Source);
                },
                stop.Token);
            downloads.Add(started.Completion);
            return started;
        }

        Task<Fetched> CopyAsync(FolderItem item, CancellationToken token) => InTurnAsync(() => folder!.Copy(item, token), token);

        async Task<T> InTurnAsync<T>(Func<Task<T>> copy, CancellationToken token)
        {
            await copies.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await copy().ConfigureAwait(false);
            }
            finally
            {
                copies.Release();
            }
        }

        // WHY first: with nothing but cards that are refused, no restore point is made for nothing.
        var intel = cards.Where(c => c.Check.Offer!.Vendor == GpuVendor.Intel).ToDictionary(c => c, c => GpuUpdater.IntelItem(c.Check, history.Current));
        bool nothing = plan.Count == 0 && followUp is null && cards.All(c => intel.TryGetValue(c, out var item) && item.Refused is not null);
        Task<RestorePointStep>? restore = null;
        InstallLoop? loop = null;
        IReadOnlyList<DeviceResult> lookedUp = [];
        try
        {
            // WHY begun first: it can take a while, and it must exist before the first install; the downloads run
            // meanwhile.
            restore = nothing
                ? Task.FromResult(new RestorePointStep(null))
                : RunRestorePoint.BeginAsync(options, plan.Count == 0 && cards.Count > 0 ? "graphics driver update" : "driver updates", firstVerified.Task, progress, stop.Token);
            var moreWork = followUp is null ? null : new MoreWork(
                followUp.HasUnchecked,
                async (planned, entries, token) =>
                {
                    var (more, all) = await followUp.FindAsync(planned, entries, platform, history.Current, log, token).ConfigureAwait(false);
                    lookedUp = all;
                    return more;
                },
                (items, first) => Download(items, first, graphics: false));
            loop = new InstallLoop(InstallCalls.Windows(platform, pack, folder), restore, firstVerified, history, progress, moreWork, stop.Token, ct);
            loop.Add(plan, Download(plan, 0, graphics: false));
            foreach (var card in cards)
            {
                if (intel.TryGetValue(card, out var found))
                {
                    loop.Add([found.Item], Download([found.Item], loop.Next, graphics: true, found.Refused), graphics: true);
                }
                else if (cardInstalls.Find(c => c.IsAlsoFor(card)) is { } first)
                {
                    loop.Add(new GpuCardTogether(card, first, history, loop.Next, progress));
                }
                else
                {
                    GpuCardInstall.CopyInstaller? copy = folder is null ? null
                        : (work, copied, token) => InTurnAsync(() => Task.Run(() => (folder.CopyInstaller ?? throw new InvalidOperationException("This folder has no graphics drivers."))(card.Check.Offer!, work, copied, token), token), token);
                    var install = new GpuCardInstall(card, history, loop.Next, count, firstVerified, progress, copy, stop.Token);
                    cardInstalls.Add(install);
                    loop.Add(install);
                }
            }

            var outcome = await loop.RunAsync().ConfigureAwait(false);
            return outcome with { LookedUp = lookedUp };
        }
        finally
        {
            progress?.Report(new RunEnding());
            await stop.CancelAsync().ConfigureAwait(false);

            // WHY wait: downloads and checks may still use the work folder, and a restore point this run began has to be
            // closed once nothing more gets installed.
            await Task.WhenAll(downloads).ConfigureAwait(false);
            if (loop is not null)
            {
                await loop.DisposeAsync().ConfigureAwait(false);
            }

            foreach (var card in cardInstalls)
            {
                await card.DisposeAsync().ConfigureAwait(false);
            }

            if (restore is not null && !await RunRestorePoint.EndAsync(restore).ConfigureAwait(false))
            {
                progress?.Report(new RestorePointNotClosed());
            }

            // The installed packages are in the DriverStore now; the downloads are no longer needed.
            DeleteWorkFolder(run, progress);
            if (OldBackups.Delete(history.Current) is var old and > 0)
            {
                log?.Invoke($"{old} old driver backup(s) deleted: a later change of the same device made them useless for a rollback.");
            }
        }
    }

    internal static void DeleteWorkFolder(DirectoryInfo folder, IProgress<UpdateEvent>? progress)
    {
        try
        {
            Directory.Delete(folder.FullName, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            progress?.Report(new WorkFolderNotDeleted(folder.FullName, ex.Message));
        }
    }

    /// <summary>The downloaders of a run. WHY one per PC maker: each may only fetch from its own maker's hosts.</summary>
    private sealed class Downloaders : IDisposable
    {
        private readonly Dictionary<string, PackageDownloader> _bySource = new(StringComparer.Ordinal);

        /// <param name="graphics">
        /// An Intel graphics package. WHY bigger limits: the catalog's CABs are 340 to 800 MB and Intel's own packages up to 900 MB
        /// (2026-12-25), close to the 1 GiB a normal driver package may have.
        /// </param>
        public PackageDownloader For(DriverCandidate candidate, bool graphics)
        {
            string key = (candidate.Download is not null ? candidate.Source : "") + (graphics ? " graphics" : "");
            lock (_bySource)
            {
                if (!_bySource.TryGetValue(key, out var downloader))
                {
                    var hosts = candidate.Download is not null ? OemCatalogs.Hosts(candidate.Source) : MicrosoftUpdateCatalogSource.DownloadHosts;
                    _bySource[key] = downloader = graphics
                        ? new PackageDownloader(hosts, maxBytes: PackageDownloader.VendorMaxBytes, totalTimeout: GpuInstallerDownload.TotalTimeout, reserveBytes: GpuInstallerDownload.ReserveBytes)
                        : new PackageDownloader(hosts);
                }

                return downloader;
            }
        }

        public void Dispose()
        {
            foreach (var downloader in _bySource.Values)
            {
                downloader.Dispose();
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
        string dir = Directory.CreateDirectory(Path.Combine(runDir, (index + 1).ToString(CultureInfo.InvariantCulture))).FullName;

        // WHY asked here and not in the lookup: the address is taken from Microsoft's live answer, right before the file.
        var download = found.Offer.Candidate.Download ?? await catalog.GetDownloadAsync(found.UpdateId, ct).ConfigureAwait(false);
        progress?.Report(new DownloadQueued(index, found.Offer.Candidate.SizeBytes));
        var bytes = progress is null ? null : new InlineProgress<DownloadProgress>(p => progress.Report(new DownloadProgressed(index, p)));
        var (cab, shared) = await files.GetAsync(
            download,
            () =>
            {
                progress?.Report(new DownloadStarted(index, count, item.Device));
                return downloader.DownloadAsync(download, dir, ct, bytes);
            },
            () => progress?.Report(new DownloadJoined(index)),
            ct).ConfigureAwait(false);
        progress?.Report(new DownloadFinished(index, download, new FileInfo(cab).Length, shared));
        return new Fetched(found.Offer, cab, found.Source) { Folder = dir };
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

    internal const string HasAddon = "Windows already has this add-on or a newer one";

    private static bool IsDevice(Device device, string instanceId) => string.Equals(device.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the device has a record of the extension that it did not have before. WHY only a new one counts: a maker
    /// may ship several extension INFs with the same ID and version, and the record does not say which one it is.
    /// </summary>
    internal static bool GotNow(IReadOnlyList<Device> before, Device device, DriverOffer offer)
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
        Kind: PackageNames.KindOf(device, offer.Candidate) is not DeviceKind.Other and var kind ? kind.ToString() : null);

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
