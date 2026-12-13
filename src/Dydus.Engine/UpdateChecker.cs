using Dydus.Core;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Offline;
using Dydus.Sources;
using Dydus.Sources.Chipset;
using Dydus.Sources.Download;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Sources.Oem;
using Dydus.Sources.Realtek;
using Dydus.Sources.WindowsUpdate;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>Progress of an update check.</summary>
public abstract record CheckEvent;

public sealed record WindowsUpdateStarted(int DeviceCount) : CheckEvent;

public sealed record WindowsUpdateFailed(string Message) : CheckEvent;

/// <summary>The PC maker's driver catalog for this model is being read (one per check).</summary>
public sealed record OemCatalogStarted(string Source) : CheckEvent;

/// <param name="Model">Null when the maker lists no catalog for this model.</param>
public sealed record OemCatalogFinished(string Source, string? Model) : CheckEvent;

public sealed record OemCatalogFailed(string Source, string Message) : CheckEvent;

public sealed record CatalogStarted(int DeviceCount, int RequestsLeft) : CheckEvent;

/// <summary>The catalog lookup of one device starts.</summary>
/// <param name="Number">1-based position in the catalog's queue.</param>
public sealed record CatalogDeviceStarted(int Number, int Total, string DeviceName) : CheckEvent;

/// <param name="RequestsLeft">What is left of the catalog's request budget. WHY: the round ends when either the devices or
/// the requests run out, and which one comes first is only known at the end.</param>
public sealed record CatalogProgressed(int Done, int Total, int RequestsLeft) : CheckEvent;

public sealed record CatalogFinished : CheckEvent;

public enum DeviceStatus
{
    UpdateAvailable,
    UpToDate,

    /// <summary>No source offered anything usable.</summary>
    NotFound,

    /// <summary>The catalog's request budget ran out before this device's turn.</summary>
    NotChecked,

    /// <summary>A source failed for this device.</summary>
    Error,
}

/// <param name="NotChecked">The catalog's request budget ran out before this device's turn.</param>
public sealed record DeviceResult(Device Device, DeviceUpdateCheck? Check, string? Error, bool NotChecked)
{
    public DeviceStatus Status =>
        Error is not null ? DeviceStatus.Error
        : Check!.Status == UpdateStatus.UpdateAvailable ? DeviceStatus.UpdateAvailable
        : NotChecked ? DeviceStatus.NotChecked
        : Check.Status == UpdateStatus.UpToDate ? DeviceStatus.UpToDate
        : DeviceStatus.NotFound;

    /// <summary>
    /// Still to be looked up in the Microsoft Update Catalog (<see cref="UpdateChecker.ContinueAsync"/> does that).
    /// WHY not only <see cref="DeviceStatus.NotChecked"/>: a device with a PC maker's offer shows as an update, but
    /// the catalog may still have a newer driver for it.
    /// </summary>
    public bool CatalogPending => NotChecked && Check is not null;
}

/// <param name="Notes">Source failures and skipped offers that don't belong to a single device.</param>
/// <param name="Gpus">Graphics cards left out of the check: they are updated only with their vendor's package (GPU check).</param>
/// <param name="GpuComponents">Devices whose driver ships in a graphics card's package, left out of the check too.</param>
public sealed record CheckRun(
    IReadOnlyList<DeviceResult> Results,
    IReadOnlyList<string> Notes,
    bool WuaFailed,
    IReadOnlyList<GpuDevice> Gpus,
    IReadOnlyList<Device> GpuComponents)
{
    /// <summary>
    /// Acer's driver pack for this PC's model, when Acer lists one. The check can't offer anything from it without
    /// downloading the whole pack, so checking it is a separate step (<see cref="AcerPacks.CheckAsync"/>).
    /// </summary>
    public AcerPack? AcerPack { get; init; }

    /// <summary>
    /// Realtek LAN devices whose installed driver is older than the one Realtek lists. Only shown: Realtek's downloads
    /// sit behind a captcha, so DYDUŚ can't fetch or install the driver.
    /// </summary>
    public IReadOnlyList<RealtekLanNote> RealtekLanNotes { get; init; } = [];

    /// <summary>
    /// There was no internet, so that nothing was found says nothing. WHY its own flag: answers kept from earlier checks
    /// make such a run look like a fresh result.
    /// </summary>
    public bool Offline { get; init; }
}

/// <summary>
/// The read-only update check (Windows Update first, then the PC maker's catalog, then the Microsoft Update Catalog's
/// budget). Never downloads a driver package or installs anything.
/// </summary>
public static class UpdateChecker
{
    /// <summary>A fresh hardware scan of this PC.</summary>
    public static HardwareDump TakeDump() => new()
    {
        CreatedUtc = DateTimeOffset.UtcNow,
        ToolVersion = ProductInfo.Version,
        System = SystemInfoReader.Read(),
        Devices = DeviceScanner.Scan(),
    };

    /// <param name="fromDump">The dump is a saved one from another PC: Windows Update can only check this PC, so it is skipped.</param>
    /// <param name="graphicsCheckFollows">The GPU check runs right after ("Scan my PC"): catalog requests are kept for its Intel GPUs.</param>
    /// <param name="history">The install history, to leave out maker packages an earlier attempt showed are not installed
    /// on a device as it is now (see <see cref="MakerRefusal"/>); null when it can't be read (not elevated) or the dump
    /// is from another PC.</param>
    /// <param name="log">Per-request diagnostics (catalog requests), or null.</param>
    public static async Task<CheckRun> CheckAsync(
        HardwareDump dump,
        TargetPlatform platform,
        bool fromDump,
        bool graphicsCheckFollows,
        InstallHistory? history,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dump);
        var (devices, gpus, components) = Checkable(dump.Devices);
        var candidates = devices.ToDictionary(d => d, _ => new List<DriverCandidate>());
        var errors = new Dictionary<Device, string>();
        var notChecked = new HashSet<Device>();
        var notes = new List<string>();
        var wuaFailed = false;
        if (!fromDump)
        {
            wuaFailed = !await AskWindowsUpdateAsync(devices, platform, history, candidates, notes, progress, ct).ConfigureAwait(false);
        }
        else
        {
            notes.Add($"{WindowsUpdateSource.SourceName} skipped: it can only check the PC DYDUŚ runs on, not a saved dump.");
        }

        // WHY before the catalog: the maker's catalog costs two requests for all devices, and every device it already
        // has an update for is left out of the catalog's small budget.
        var acerPack = await AskOemCatalogAsync(dump.System, dump.Devices, devices, platform, fromDump ? null : history, candidates, notes, progress, log, ct).ConfigureAwait(false);

        // WHY after the maker's catalog and before the Microsoft Update Catalog: devices AMD's package has an update for
        // are left out of the catalog's small budget too. Not from a dump: the package is unpacked and ranked on this PC.
        if (!fromDump)
        {
            await AskAmdChipsetAsync(dump.Devices, devices, platform, history, candidates, notes, progress, log, ct).ConfigureAwait(false);
        }

        // WHY a reserve: "Scan my PC" checks the graphics cards right after this, and an Intel GPU is looked up in the
        // catalog too. Without it the Drivers check would often use up the whole budget first.
        int reserve = !graphicsCheckFollows || fromDump ? 0 : gpus.Count(g => g.Vendor == GpuVendor.Intel) * GpuChecker.CatalogRequestsPerIntelGpu;
        bool makerAnswered = OemCatalogs.SourceFor(dump.System) is { } maker && !notes.Any(n => n.StartsWith($"{maker} failed", StringComparison.Ordinal));
        var reach = await AskCatalogAsync(devices, platform, history, candidates, errors, notChecked, notes, reserve, networkFirst: fromDump, stopWhenUnreachable: wuaFailed, progress, log, ct).ConfigureAwait(false);
        var realtek = await AskRealtekLanAsync(devices, notes, log, ct).ConfigureAwait(false);

        var results = devices
            .Select(d => new DeviceResult(
                d,
                errors.ContainsKey(d) ? null : DriverRanker.Check(d, platform, candidates[d]),
                errors.GetValueOrDefault(d),
                notChecked.Contains(d)))
            .ToArray();
        // WHY not from a dump: checking the pack works only on the PC it runs on (it ranks against this PC's devices).
        return new CheckRun(results, notes, wuaFailed, gpus, components)
        {
            AcerPack = fromDump ? null : acerPack,
            RealtekLanNotes = realtek,

            Offline = IsOffline(wuaFailed, makerAnswered, reach, Connectivity.MayHaveInternet),
        };
    }

    /// <summary>
    /// Looks up, in the Microsoft Update Catalog only, the devices <paramref name="previous"/> left "not checked" because
    /// the catalog's request budget ran out. Every other result stays as it was. WHY not a whole new check: Windows
    /// Update and the PC maker's catalog already answered for these devices, and asking them again only takes time.
    /// The GUI calls this once the budget is free again, so the user doesn't have to start anything.
    /// </summary>
    /// <param name="history">See <see cref="CheckAsync"/>.</param>
    /// <returns><paramref name="previous"/> with the looked-up devices re-ranked; devices the budget still didn't reach
    /// stay "not checked".</returns>
    public static async Task<CheckRun> ContinueAsync(
        CheckRun previous,
        TargetPlatform platform,
        InstallHistory? history,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var pending = previous.Results.Where(r => r.CatalogPending).ToList();
        if (pending.Count == 0)
        {
            return previous;
        }

        var candidates = pending.ToDictionary(r => r.Device, KnownCandidates);
        var errors = new Dictionary<Device, string>();
        var notChecked = new HashSet<Device>();
        var notes = new List<string>();
        await AskCatalogAsync([.. candidates.Keys], platform, history, candidates, errors, notChecked, notes, reserve: 0, networkFirst: false, stopWhenUnreachable: false, progress, log, ct).ConfigureAwait(false);
        var run = Merge(previous, platform, candidates, errors, notChecked);
        return notes.Count == 0 ? run : run with { Notes = [.. run.Notes, .. notes] };
    }

    /// <summary>
    /// What the earlier check found for a device: its best offer and every rejected candidate. WHY that is enough:
    /// other offers it had lost to the best one, so they can't win after the catalog's candidates are added either.
    /// </summary>
    internal static List<DriverCandidate> KnownCandidates(DeviceResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var known = new List<DriverCandidate>();
        if (result.Check is { } check)
        {
            if (check.Best is { } best)
            {
                known.Add(best.Candidate);
            }

            known.AddRange(check.Rejected.Select(r => r.Candidate));
        }

        return known;
    }

    /// <summary>The previous results with the devices in <paramref name="candidates"/> ranked again.</summary>
    internal static CheckRun Merge(
        CheckRun previous,
        TargetPlatform platform,
        IReadOnlyDictionary<Device, List<DriverCandidate>> candidates,
        IReadOnlyDictionary<Device, string> errors,
        IReadOnlySet<Device> notChecked)
    {
        var results = previous.Results
            .Select(r => !candidates.TryGetValue(r.Device, out var found)
                ? r
                : new DeviceResult(
                    r.Device,
                    errors.ContainsKey(r.Device) ? null : DriverRanker.Check(r.Device, platform, found),
                    errors.GetValueOrDefault(r.Device),
                    notChecked.Contains(r.Device)))
            .ToArray();
        return previous with { Results = results };
    }

    /// <summary>
    /// The devices a driver check looks at, and the ones it leaves out. WHY GPUs are not looked up at all: they are
    /// never offered an INF driver (it would get out of step with the vendor's control panel software), and asking the
    /// catalog about them would only spend its small budget. The same goes for the devices installed with a GPU's
    /// package (AMD Crash Defender, the card's HDMI audio ...).
    /// </summary>
    internal static (List<Device> Devices, IReadOnlyList<GpuDevice> Gpus, IReadOnlyList<Device> Components) Checkable(IReadOnlyList<Device> all)
    {
        var gpus = GpuDevices.Find(all);
        var components = GpuPackageComponents.Find(all);
        var componentIds = components.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var devices = all
            .Where(d => d.HardwareIds.Count > 0 && !GpuDevices.IsGpu(d) && !componentIds.Contains(d.InstanceId))
            .ToList();
        return (devices, gpus, components);
    }

    /// <summary>One Windows Update search covers every device; no per-device requests. False when the search failed.</summary>
    private static async Task<bool> AskWindowsUpdateAsync(
        List<Device> devices,
        TargetPlatform platform,
        InstallHistory? history,
        Dictionary<Device, List<DriverCandidate>> candidates,
        List<string> notes,
        IProgress<CheckEvent>? progress,
        CancellationToken ct)
    {
        progress?.Report(new WindowsUpdateStarted(devices.Count));
        var wua = new WindowsUpdateSource();
        try
        {
            await wua.SearchAsync(ct).ConfigureAwait(false);
            foreach (var device in devices)
            {
                candidates[device].AddRange(WithoutRefused(device, await wua.FindCandidatesAsync(device, platform, ct).ConfigureAwait(false), history, notes));
            }
        }
        catch (SourceException ex)
        {
            notes.Add($"{WindowsUpdateSource.SourceName} failed: {ex.Message}");
            progress?.Report(new WindowsUpdateFailed(ex.Message));
            return false;
        }

        foreach (string title in wua.SkippedTitles)
        {
            notes.Add($"{WindowsUpdateSource.SourceName} offer skipped, no version in its title: {title}");
        }

        return true;
    }

    /// <summary>
    /// The candidates without the drivers Windows already refused on this device (<see cref="CatalogRefusal"/>), with a note
    /// for each one left out.
    /// </summary>
    internal static IEnumerable<DriverCandidate> WithoutRefused(Device device, IReadOnlyList<DriverCandidate> found, InstallHistory? history, List<string> notes)
    {
        if (history is null)
        {
            return found;
        }

        var kept = new List<DriverCandidate>(found.Count);
        foreach (var candidate in found)
        {
            if (CatalogRefusal.Find(history.Entries, device, candidate) is not { } earlier)
            {
                kept.Add(candidate);
                continue;
            }

            // WHY once: the catalog lists the same driver under several IDs, and Windows Update may name it too.
            string note = $"{device.DisplayName}: {candidate.Version} not offered again: an earlier attempt kept the current driver {earlier.Old.Version} ({earlier.Message ?? "no reason recorded"}).";
            if (!notes.Contains(note, StringComparer.Ordinal))
            {
                notes.Add(note);
            }
        }

        return kept;
    }

    /// <summary>
    /// The PC maker's catalog for this model (Dell, HP, Lenovo). A failure is a note, not a device error: the other sources
    /// still checked every device.
    /// </summary>
    /// <param name="allDevices">Every device of the dump, also those not checked here (GPUs): Lenovo's conditions ask
    /// whether a device is present at all.</param>
    /// <returns>Acer's driver pack for the model, when the PC is an Acer Acer lists (its catalog has no per-driver data).</returns>
    private static async Task<AcerPack?> AskOemCatalogAsync(
        SystemInfo system,
        IReadOnlyList<Device> allDevices,
        List<Device> devices,
        TargetPlatform platform,
        InstallHistory? history,
        Dictionary<Device, List<DriverCandidate>> candidates,
        List<string> notes,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        if (OemCatalogs.SourceFor(system) is not { } source)
        {
            return null;
        }

        progress?.Report(new OemCatalogStarted(source));
        if (source == AcerCatalog.SourceName)
        {
            return await AskAcerAsync(system, platform, notes, progress, log, ct).ConfigureAwait(false);
        }

        OemCatalog? catalog;
        try
        {
            var deviceIds = allDevices.SelectMany(d => d.HardwareIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
            catalog = await OemCatalogs.LoadAsync(system, platform, deviceIds, log, ct).ConfigureAwait(false);
        }
        catch (SourceException ex)
        {
            notes.Add($"{source} failed: {ex.Message}");
            progress?.Report(new OemCatalogFailed(source, ex.Message));
            return null;
        }

        progress?.Report(new OemCatalogFinished(source, catalog?.Model));
        if (catalog is null)
        {
            notes.Add($"{source} lists no driver catalog for this model.");
            return null;
        }

        if (catalog.Note is { } note)
        {
            notes.Add(note);
        }

        foreach (var device in devices)
        {
            var ids = DriverRanker.UsableIds(device);
            var skipped = new HashSet<string>(StringComparer.Ordinal);
            foreach (var candidate in catalog.Candidates.Where(c => c.HardwareIds.Any(id => ids.Contains(id, StringComparer.OrdinalIgnoreCase))))
            {
                if (history is not null && MakerRefusal.Find(history.Entries, device, candidate) is { } earlier)
                {
                    // One note per package and device, even when the package lists the device more than once.
                    if (skipped.Add(earlier.Source))
                    {
                        notes.Add($"{earlier.Source} for {device.DisplayName} not offered again: an earlier attempt kept the current driver {earlier.Old.Version} ({earlier.Message ?? "no reason recorded"}).");
                    }

                    continue;
                }

                candidates[device].Add(candidate);
            }
        }

        return null;
    }

    /// <summary>
    /// AMD's chipset package, on an AMD desktop (<see cref="AmdChipset.Applies"/>). A failure is a note, not a device
    /// error: the other sources still checked every device.
    /// </summary>
    private static async Task AskAmdChipsetAsync(
        IReadOnlyList<Device> allDevices,
        List<Device> devices,
        TargetPlatform platform,
        InstallHistory? history,
        Dictionary<Device, List<DriverCandidate>> candidates,
        List<string> notes,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        if (!AmdChipset.Applies(allDevices, platform, PowerInfo.ReadIsLaptop()))
        {
            return;
        }

        // WHY elevated only: the package is unpacked by a task that runs as LocalSystem, and its cache is admin-only.
        // The background check (standard user) leaves it out.
        if (!Elevation.IsElevated())
        {
            notes.Add($"{AmdChipsetPage.SourceName} not checked: it is checked only when {ProductInfo.Name} runs as administrator.");
            return;
        }

        progress?.Report(new AmdChipsetStarted());
        AmdChipsetPackage package;
        try
        {
            package = await AmdChipset.PrepareAsync(platform, progress, log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SourceException or PackageDownloadException or PackageVerificationException or ScheduledTaskException or IOException or UnauthorizedAccessException)
        {
            notes.Add($"{AmdChipsetPage.SourceName} failed: {ex.Message}");
            progress?.Report(new AmdChipsetFailed(ex.Message));
            return;
        }

        int offers = 0;
        foreach (var device in devices)
        {
            if (history is not null && MakerRefusal.Find(history.Entries, device, package.Template) is { } earlier)
            {
                notes.Add($"{earlier.Source} for {device.DisplayName} not offered again: an earlier attempt kept the current driver {earlier.Old.Version} ({earlier.Message ?? "no reason recorded"}).");
                continue;
            }

            if (AmdChipset.Choose(package, device, platform, out _) is { } choice)
            {
                candidates[device].Add(choice.Offer.Candidate);
                offers++;
            }
            else if (AmdChipset.Updates(package, device, platform) > 1)
            {
                notes.Add($"{AmdChipsetPage.SourceName} {package.Revision} has more than one newer driver for {device.DisplayName}; AMD's setup picks one by processor, so {ProductInfo.Name} offers none.");
            }
        }

        log?.Invoke($"{AmdChipsetPage.SourceName}: {package.Infs.Count} INFs, an update for {offers} devices");
        progress?.Report(new AmdChipsetFinished(package.Revision, offers));
    }

    /// <summary>
    /// Realtek's LAN driver page, only when the PC has a Realtek PCIe network adapter. A failure is a note: the other
    /// sources already checked the device.
    /// </summary>
    private static async Task<IReadOnlyList<RealtekLanNote>> AskRealtekLanAsync(
        List<Device> devices, List<string> notes, Action<string>? log, CancellationToken ct)
    {
        var lan = devices.Where(RealtekLan.IsRealtekLan).ToList();
        if (lan.Count == 0)
        {
            return [];
        }

        IReadOnlyList<RealtekLanRelease> releases;
        try
        {
            releases = await RealtekLanPage.FetchAsync(log, ct).ConfigureAwait(false);
        }
        catch (SourceException ex)
        {
            notes.Add($"{RealtekLanPage.SourceName} failed: {ex.Message}");
            return [];
        }

        var found = RealtekLan.Compare(lan, releases);
        log?.Invoke($"{RealtekLanPage.SourceName}: {string.Join(", ", releases.Select(RealtekLan.Describe))}; newer for {found.Count} of {lan.Count} devices");
        return found;
    }

    private static async Task<AcerPack?> AskAcerAsync(
        SystemInfo system, TargetPlatform platform, List<string> notes, IProgress<CheckEvent>? progress, Action<string>? log, CancellationToken ct)
    {
        try
        {
            var pack = await AcerPacks.FindAsync(system, platform, log, ct).ConfigureAwait(false);
            progress?.Report(new OemCatalogFinished(AcerCatalog.SourceName, pack?.Model));
            notes.Add(pack is null
                ? $"{AcerCatalog.SourceName} lists no driver pack for this model."
                : $"{AcerCatalog.SourceName} has a driver pack for the {pack.Model} ({pack.Date:yyyy-MM-dd}, Windows {pack.Release}). Checking it downloads the whole pack (about 2 GB).");
            return pack;
        }
        catch (SourceException ex)
        {
            notes.Add($"{AcerCatalog.SourceName} failed: {ex.Message}");
            progress?.Report(new OemCatalogFailed(AcerCatalog.SourceName, ex.Message));
            return null;
        }
    }

    /// <summary>The devices to look up in the Microsoft Update Catalog, in the order the budget is spent on them.</summary>
    internal static List<Device> CatalogQueue(
        IEnumerable<Device> devices,
        Dictionary<Device, List<DriverCandidate>> candidates,
        TargetPlatform platform,
        bool networkFirst)
    {
        // WHY a PC maker's offer doesn't take a device out: it is provisional. At install the package's own INF decides,
        // and if it isn't an update for this device variant, a catalog driver must still have been found. Those
        // devices go last, as their maker's offer is usually right.
        bool HasUpdate(Device d, Func<DriverCandidate, bool> which) =>
            DriverRanker.Check(d, platform, [.. candidates[d].Where(which)]).Status == UpdateStatus.UpdateAvailable;

        // WHY network adapters first for a saved list: the list usually comes from a PC without internet, and its
        // network driver is the one that matters before the budget runs out. The sorts are stable, so the budget
        // order stays within each group.
        return MicrosoftUpdateCatalogSource.BudgetOrder(devices.Where(d => !HasUpdate(d, c => c.Download is null)))
            .OrderBy(d => !(networkFirst && NetworkAdapters.IsNetworkAdapter(d)))
            .ThenBy(d => HasUpdate(d, _ => true))
            .ToList();
    }

    /// <summary>
    /// The catalog only gets a small request budget per run (it rate-limits per client), spent on the most
    /// valuable devices first. Devices Windows Update already has an update for are left out. Once the budget
    /// is used up the remaining devices are marked "not checked" instead of waiting for it to refill.
    /// </summary>
    /// <param name="reserve">Requests to leave unused, for the graphics check that follows.</param>
    /// <param name="stopWhenUnreachable">
    /// Windows Update failed already: the first request that can't even connect ends the round. WHY: without internet every
    /// further one fails the same way and only uses up the budget the next scan needs.
    /// </param>
    private static async Task<CatalogReach> AskCatalogAsync(
        List<Device> devices,
        TargetPlatform platform,
        InstallHistory? history,
        Dictionary<Device, List<DriverCandidate>> candidates,
        Dictionary<Device, string> errors,
        HashSet<Device> notChecked,
        List<string> notes,
        int reserve,
        bool networkFirst,
        bool stopWhenUnreachable,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        bool HasUpdate(Device d) =>
            DriverRanker.Check(d, platform, candidates[d]).Status == UpdateStatus.UpdateAvailable;
        var queue = CatalogQueue(devices, candidates, platform, networkFirst);
        if (queue.Count == 0)
        {
            return CatalogReach.NotAsked;
        }

        bool unreachable = false;
        var quota = CatalogQuota.Default();
        int budget = quota.Remaining;
        progress?.Report(new CatalogStarted(queue.Count, quota.Remaining));
        using var catalog = new MicrosoftUpdateCatalogSource(ResponseCache.Default("microsoft-catalog"), quota, log);
        for (int i = 0; i < queue.Count; i++)
        {
            var device = queue[i];

            // WHY a full device's worth on top: a lookup may send up to that many requests, and the reserve must
            // still be there after it.
            if (reserve > 0 && quota.Remaining < reserve + MicrosoftUpdateCatalogSource.MaxRequestsPerDevice)
            {
                log?.Invoke($"Catalog requests left for the graphics check: {quota.Remaining}; remaining devices not checked.");
                notChecked.UnionWith(queue.Skip(i));
                break;
            }

            progress?.Report(new CatalogDeviceStarted(i + 1, queue.Count, device.DisplayName));
            try
            {
                candidates[device].AddRange(WithoutRefused(device, await catalog.FindCandidatesAsync(device, platform, ct).ConfigureAwait(false), history, notes));
            }
            catch (SourceQuotaException ex)
            {
                log?.Invoke(ex.Message);
                notChecked.UnionWith(queue.Skip(i));
                break;
            }
            catch (SourceException ex) when (stopWhenUnreachable && IsUnreachable(ex))
            {
                log?.Invoke($"No connection, so the catalog is not asked any further: {ex.Message}");
                notChecked.UnionWith(queue.Skip(i));
                unreachable = true;
                break;
            }
            catch (SourceException ex) when (HasUpdate(device))
            {
                // The maker's offer still stands; an error would hide it.
                log?.Invoke($"Catalog failed for {device.DisplayName}: {ex.Message}");
            }
            catch (SourceException ex)
            {
                errors[device] = ex.Message;
            }

            progress?.Report(new CatalogProgressed(i + 1, queue.Count, quota.Remaining));
        }

        progress?.Report(new CatalogFinished());
        return unreachable ? CatalogReach.Unreachable : quota.Remaining == budget ? CatalogReach.NotAsked : CatalogReach.Asked;
    }

    /// <summary>What a round learned about the connection to the Microsoft Update Catalog.</summary>
    internal enum CatalogReach
    {
        /// <summary>No request was sent: every answer was still in the cache, or there was nothing to ask.</summary>
        NotAsked,
        Asked,
        Unreachable,
    }

    /// <summary>
    /// Whether the PC has no internet. WHY Windows' own opinion counts only when no source was asked: it can be wrong (a
    /// firewall or a privacy tool blocks its test), and a source that answered proves the opposite.
    /// </summary>
    internal static bool IsOffline(bool wuaFailed, bool makerAnswered, CatalogReach reach, Func<bool> mayHaveInternet) =>
        wuaFailed && !makerAnswered && (reach == CatalogReach.Unreachable || (reach == CatalogReach.NotAsked && !mayHaveInternet()));

    /// <summary>The request never got to the server: its name was not found, or nothing answered there.</summary>
    internal static bool IsUnreachable(SourceException ex) =>
        ex.InnerException is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError };
}
