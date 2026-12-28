using System.Collections.Concurrent;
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
using Dydus.Sources.Intel;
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

/// <param name="Offers">How many devices of this PC it offers a driver for.</param>
public sealed record WindowsUpdateFinished(int Offers) : CheckEvent;

public sealed record WindowsUpdateFailed(string Message, SourceProblem Problem) : CheckEvent;

/// <summary>The PC maker's driver catalog for this model is being read (one per check).</summary>
public sealed record OemCatalogStarted(string Source) : CheckEvent;

/// <param name="Model">Null when the maker lists no catalog for this model.</param>
public sealed record OemCatalogFinished(string Source, string? Model) : CheckEvent;

public sealed record OemCatalogFailed(string Source, string Message, SourceProblem Problem) : CheckEvent;

public sealed record CatalogStarted(int DeviceCount) : CheckEvent;

/// <summary>The searches for one more device are done. The devices are asked about side by side, so in no fixed order.</summary>
public sealed record CatalogProgressed(int Done, int Total, string DeviceName) : CheckEvent;

/// <param name="NotChecked">Devices left for later, because the catalog asked to slow down.</param>
/// <param name="Failure">Set when it could not be asked about some devices for another reason.</param>
public sealed record CatalogFinished(int Checked, int NotChecked, SourceFailure? Failure = null) : CheckEvent;

public enum DeviceStatus
{
    UpdateAvailable,
    UpToDate,

    /// <summary>No source offered anything usable.</summary>
    NotFound,

    /// <summary>The catalog asked to slow down before this device was looked up.</summary>
    NotChecked,

    /// <summary>A source failed for this device.</summary>
    Error,
}

/// <param name="NotChecked">The catalog asked to slow down before this device was looked up.</param>
public sealed record DeviceResult(Device Device, DeviceUpdateCheck? Check, string? Error, bool NotChecked)
{
    public DeviceStatus Status =>
        Error is not null ? DeviceStatus.Error
        : Check!.Status == UpdateStatus.UpdateAvailable ? DeviceStatus.UpdateAvailable
        : NotChecked ? DeviceStatus.NotChecked
        : Check.Status == UpdateStatus.UpToDate ? DeviceStatus.UpToDate
        : DeviceStatus.NotFound;

    /// <summary>
    /// Everything the sources found for a device that is not looked up completely; null for the others. WHY kept: the next
    /// round ranks again, and an offer that lost to another one can win when that one turns out not to be available.
    /// </summary>
    internal IReadOnlyList<DriverCandidate>? Found { get; init; }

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
    /// Realtek LAN devices whose installed driver is older than the one Realtek lists, when no source offers a newer one. Only
    /// shown: Realtek's downloads sit behind a captcha, so DYDUŚ can't fetch or install the driver.
    /// </summary>
    public IReadOnlyList<RealtekLanNote> RealtekLanNotes { get; init; } = [];

    /// <summary>
    /// The sources that gave nothing, or not for all devices, and why. Without Realtek's page: it only tells of drivers DYDUŚ can't
    /// install anyway. WHY kept: with one of them nobody can say that the drivers are up to date.
    /// </summary>
    public IReadOnlyList<SourceFailure> Failures { get; init; } = [];

    /// <summary>A source answered over the internet in this check, so the PC's connection works. False also when nobody was asked.</summary>
    public bool InternetWorks { get; init; }

    /// <summary>
    /// There was no internet, so that nothing was found says nothing. WHY its own flag: answers kept from earlier checks
    /// make such a run look like a fresh result.
    /// </summary>
    public bool Offline { get; init; }

    /// <summary>
    /// What Windows Update has for the PC's devices, by instance ID, graphics cards too. WHY next to the offers: it is what
    /// Windows may install by itself, also when it is older than the driver the device has.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<WindowsUpdateDriver>> WindowsUpdateDrivers { get; init; } = new Dictionary<string, IReadOnlyList<WindowsUpdateDriver>>();
}

/// <summary>
/// The read-only update check: Windows Update, the PC maker's catalog, Intel's own list, AMD's chipset package, the Microsoft Update
/// Catalog and Realtek's page, all at the same time. Never installs anything, and downloads no driver package but
/// two kinds that have to be read from their inside: AMD's chipset package, and a small one for a wired Realtek adapter.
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
    /// <param name="history">The install history, to leave out maker packages an earlier attempt showed are not installed
    /// on a device as it is now (see <see cref="MakerRefusal"/>); null when it can't be read (not elevated) or the dump
    /// is from another PC.</param>
    /// <param name="log">Per-request diagnostics (catalog requests), or null.</param>
    public static Task<CheckRun> CheckAsync(
        HardwareDump dump,
        TargetPlatform platform,
        bool fromDump,
        InstallHistory? history,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct) => CheckAsync(dump, only: null, platform, fromDump, history, early: null, progress, log, ct);

    /// <summary>
    /// The same check of this PC for a window that shows what there is before Windows Update has answered. WHY only that source: it
    /// takes 5 to 80 seconds, all the others together about one.
    /// </summary>
    /// <param name="early">
    /// Gets the results without Windows Update, once, when it is the only source still to answer. Not called when it answers first, and
    /// not when the PC may have no internet: only Windows Update's answer can tell. The task's own result is the same with and without it.
    /// </param>
    public static Task<CheckRun> CheckAsync(
        HardwareDump dump,
        TargetPlatform platform,
        InstallHistory? history,
        Action<CheckRun>? early,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct) => CheckAsync(dump, only: null, platform, fromDump: false, history, early, progress, log, ct);

    /// <summary>
    /// Checks only <paramref name="devices"/> of this PC again, at the end of an install run. WHY without Windows Update: its
    /// search takes as long as all the others together, and its drivers are installed from the catalog anyway, which is asked.
    /// </summary>
    internal static Task<CheckRun> CheckAgainAsync(
        HardwareDump dump, IReadOnlyList<Device> devices, TargetPlatform platform, InstallHistory? history, Action<string>? log, CancellationToken ct) =>
        CheckAsync(dump, devices, platform, fromDump: false, history, early: null, progress: null, log, ct);

    /// <param name="only">The devices to check; null for all of them, with everything a whole check asks.</param>
    private static async Task<CheckRun> CheckAsync(
        HardwareDump dump,
        IReadOnlyList<Device>? only,
        TargetPlatform platform,
        bool fromDump,
        InstallHistory? history,
        Action<CheckRun>? early,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dump);
        var (devices, gpus, components) = Checkable(dump.Devices);
        if (only is not null)
        {
            var ids = only.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            devices.RemoveAll(d => !ids.Contains(d.InstanceId));
        }

        var known = fromDump ? null : history;
        using var catalog = NewCatalog(log);

        // WHY Task.Run around each: they all start with work that blocks (COM, files, parsing), and none waits for another.
        // WHY all at once: one after another, a check took as long as all of them together, most of it waiting for answers.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var windowsUpdate = only is not null
            ? Task.FromResult(new WindowsUpdateAnswer(new Findings(), Failed: false))
            : Task.Run(() => AskWindowsUpdateAsync(dump.Devices, devices, platform, known, fromDump, progress, log, stop.Token), CancellationToken.None);
        var maker = Task.Run(() => AskOemCatalogAsync(dump.System, dump.Devices, devices, platform, known, progress, log, stop.Token), CancellationToken.None);

        // WHY not from a dump: the package is unpacked and ranked on this PC.
        var chipset = fromDump
            ? Task.FromResult(new Findings())
            : Task.Run(() => AskAmdChipsetAsync(dump.Devices, devices, platform, known, progress, log, stop.Token), CancellationToken.None);
        var microsoft = Task.Run(() => AskCatalogAsync(catalog, CatalogQueue(devices, networkFirst: fromDump), platform, known, progress, log, stop.Token), CancellationToken.None);
        var realtek = Task.Run(() => AskRealtekLanAsync(only is null ? devices : [], log, stop.Token), CancellationToken.None);
        var intel = Task.Run(() => AskIntelAsync(devices, platform, known, log, stop.Token), CancellationToken.None);
        var run = await CollectAsync(
            new Asked(windowsUpdate, maker, chipset, microsoft, realtek, intel),
            devices,
            platform,
            known,
            (id, version) => catalog.FindExactAsync(id, version, platform, ct),
            hasMaker: OemCatalogs.SourceFor(dump.System) is not null,
            Connectivity.MayHaveInternet,
            early is null ? null : found => early(Whole(found)),
            log,
            stop).ConfigureAwait(false);
        return Whole(run);

        // WHY the pack not from a dump: checking it works only on the PC it runs on (it ranks against this PC's devices).
        CheckRun Whole(CheckRun found) => found with { Gpus = gpus, GpuComponents = components, AcerPack = fromDump ? null : found.AcerPack };
    }

    /// <summary>The sources of one check, each of them asked already. WHY as tasks: the tests let them answer in any order.</summary>
    internal sealed record Asked(
        Task<WindowsUpdateAnswer> WindowsUpdate,
        Task<(Findings Findings, AcerPack? Pack)> Maker,
        Task<Findings> Chipset,
        Task<CatalogFindings> Catalog,
        Task<(IReadOnlyList<RealtekLanNote> Newer, Findings Findings)> Realtek,
        Task<Findings> Intel);

    /// <summary>Waits for the sources and makes one result per device from what they found.</summary>
    /// <param name="findExact">See <see cref="ResolveWindowsUpdateAsync"/>.</param>
    /// <param name="hasMaker">The PC's maker has a catalog DYDUŚ can read.</param>
    /// <param name="early">See <see cref="CheckAsync(HardwareDump, TargetPlatform, InstallHistory?, Action{CheckRun}?, IProgress{CheckEvent}?, Action{string}?, CancellationToken)"/>.</param>
    /// <param name="stop">Stops the sources that still run when one of them throws.</param>
    internal static async Task<CheckRun> CollectAsync(
        Asked asked,
        IReadOnlyList<Device> devices,
        TargetPlatform platform,
        InstallHistory? known,
        Func<string, DriverVersion, Task<DriverCandidate?>> findExact,
        bool hasMaker,
        Func<bool> mayHaveInternet,
        Action<CheckRun>? early,
        Action<string>? log,
        CancellationTokenSource stop)
    {
        Task[] others = [asked.Maker, asked.Chipset, asked.Catalog, asked.Realtek, asked.Intel];
        bool shown = false;

        // WHY one of the tasks waited for: the sources' findings are not made for two readers at a time, and an error in it ends the check like any other.
        await AllOrStopAsync([asked.WindowsUpdate, .. others, .. early is null ? Array.Empty<Task>() : [ShowEarlyAsync()]], stop).ConfigureAwait(false);

        var answer = await asked.WindowsUpdate.ConfigureAwait(false);
        var fromMaker = (await asked.Maker.ConfigureAwait(false)).Findings;
        var fromChipset = await asked.Chipset.ConfigureAwait(false);
        var fromIntel = await asked.Intel.ConfigureAwait(false);
        var fromCatalog = await ResolveWindowsUpdateAsync(
            answer.Findings,
            await asked.Catalog.ConfigureAwait(false),
            findExact,
            d => [.. fromMaker.Of(d), .. fromChipset.Of(d), .. fromIntel.Of(d)],
            platform,
            known,
            log).ConfigureAwait(false);
        return await RunOfAsync(answer, fromCatalog).ConfigureAwait(false);

        async Task ShowEarlyAsync()
        {
            // WHY no exception here: a source that failed this way is dealt with above.
            await Task.WhenAll(others).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (asked.WindowsUpdate.IsCompleted || !others.All(o => o.IsCompletedSuccessfully))
            {
                return;
            }

            var catalog = await asked.Catalog.ConfigureAwait(false);
            if (!IsOffline(wuaFailed: true, await MakerAnsweredAsync().ConfigureAwait(false), catalog.Reach, mayHaveInternet))
            {
                var run = await RunOfAsync(new WindowsUpdateAnswer(new Findings(), Failed: false), catalog).ConfigureAwait(false);
                shown = true;
                early!(run);
            }
        }

        async Task<bool> MakerAnsweredAsync() =>
            (await asked.Intel.ConfigureAwait(false)).Devices.Count > 0 || (hasMaker && (await asked.Maker.ConfigureAwait(false)).Findings.Failure is null);

        async Task<CheckRun> RunOfAsync(WindowsUpdateAnswer windowsUpdate, CatalogFindings catalog)
        {
            var (maker, acerPack) = await asked.Maker.ConfigureAwait(false);
            var (realtekNotes, realtek) = await asked.Realtek.ConfigureAwait(false);

            // The order the sources are listed in is also the order of the notes.
            Findings[] sources = [windowsUpdate.Findings, maker, await asked.Chipset.ConfigureAwait(false), catalog.Findings, realtek, await asked.Intel.ConfigureAwait(false)];
            var candidates = devices.ToDictionary(d => d, d => sources.SelectMany(f => f.Of(d)).ToList());
            var notes = sources.SelectMany(f => f.Notes).Distinct(StringComparer.Ordinal).ToList();
            var results = Results(devices, platform, candidates, catalog, notCheckedWhenUnreachable: windowsUpdate.Failed);
            bool makerAnswered = await MakerAnsweredAsync().ConfigureAwait(false);
            return new CheckRun(results, notes, windowsUpdate.Failed, [], [])
            {
                AcerPack = acerPack,

                // WHY not next to an offer: the catalog's driver goes in with one click; what Realtek has on top of it can be said after that.
                RealtekLanNotes = [.. realtekNotes.Where(n => results.Any(r => r.Device == n.Device && r.Status != DeviceStatus.UpdateAvailable))],

                Failures = [.. sources.Select(f => f.Failure).OfType<SourceFailure>().Select(f => WithoutPending(f, results, catalog.Errors)).OfType<SourceFailure>()],

                // WHY not by Windows Update's answer: it may come from what the PC already knew.
                InternetWorks = makerAnswered || catalog.Reach == CatalogReach.Asked,

                // WHY never after early results: they are on the screen, and a connection lost since then is no reason to take them away.
                Offline = !shown && IsOffline(windowsUpdate.Failed, makerAnswered, catalog.Reach, mayHaveInternet),
                WindowsUpdateDrivers = windowsUpdate.Drivers,
            };
        }
    }

    /// <summary>What one source found: candidates per device, and notes. WHY one per source: the sources run side by side.</summary>
    internal sealed class Findings
    {
        private readonly Dictionary<Device, List<DriverCandidate>> _candidates = [];

        public List<string> Notes { get; } = [];

        /// <summary>Set when the source gave nothing, or not for all devices.</summary>
        public SourceFailure? Failure { get; private set; }

        /// <summary>The source is left out of this check: a note for the log, and <see cref="Failure"/> for the user.</summary>
        public SourceProblem Fail(string source, Exception error, Action<string>? log, int devices = 0)
        {
            var problem = ProblemOf(error);
            if (devices == 0)
            {
                Notes.Add($"{source} failed: {error.Message}");
            }

            if (problem == SourceProblem.Own)
            {
                // WHY the whole of it: nobody expected this one, and a bug report has to say where it came from.
                log?.Invoke($"{source}: unexpected error: {error}");
            }

            Failure = new SourceFailure(source, problem, devices) { Cause = ErrorCauses.Of(error), Technical = ErrorDetails.Of(error) };
            return problem;
        }

        public List<DriverCandidate> Of(Device device)
        {
            if (!_candidates.TryGetValue(device, out var list))
            {
                _candidates[device] = list = [];
            }

            return list;
        }

        public IReadOnlyList<Device> Devices => [.. _candidates.Where(c => c.Value.Count > 0).Select(c => c.Key)];
    }

    /// <summary>What the Microsoft Update Catalog said, with the lookups that failed.</summary>
    internal sealed record CatalogFindings(Findings Findings, IReadOnlyDictionary<Device, SourceException> Errors, CatalogReach Reach);

    /// <summary>As <see cref="SourceProblems.Of"/>; a file that is not signed or packed as expected is an answer nobody can use, too.</summary>
    internal static SourceProblem ProblemOf(Exception error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (e is PackageVerificationException)
            {
                return SourceProblem.Unreadable;
            }
        }

        return SourceProblems.Of(error);
    }

    /// <summary>
    /// For the one place in every source's part of the check that catches: everything but the user's "Cancel". WHY not only the errors
    /// a source is known to throw: a maker can answer anything one day, and an error nobody thought of in one source must not take the
    /// others' results along, or the app.
    /// </summary>
    internal static bool IsFailure(Exception error, CancellationToken ct) => error is not OperationCanceledException || !ct.IsCancellationRequested;

    private static MicrosoftUpdateCatalogSource NewCatalog(Action<string>? log) =>
        new(ResponseCache.Default("microsoft-catalog"), CatalogPace.Shared, log);

    /// <summary>Waits for all; the first one that throws (a cancel, or a bug) stops the others, which must not outlive the check.</summary>
    private static async Task AllOrStopAsync(Task[] tasks, CancellationTokenSource stop)
    {
        var left = tasks.ToList();
        while (left.Count > 0)
        {
            var done = await Task.WhenAny(left).ConfigureAwait(false);
            left.Remove(done);
            if (!done.IsCompletedSuccessfully)
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }
        }

        // WHY the failure before a cancel: the cancels are those of the others, stopped because of it.
        if (tasks.FirstOrDefault(t => t.IsFaulted) is { } failed)
        {
            await failed.ConfigureAwait(false);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>One result per device from everything that was found for it.</summary>
    /// <param name="notCheckedWhenUnreachable">
    /// Windows Update failed too, so the PC most likely has no internet: devices the catalog could not be reached for
    /// count as not checked yet instead of failed.
    /// </param>
    internal static DeviceResult[] Results(
        IEnumerable<Device> devices,
        TargetPlatform platform,
        IReadOnlyDictionary<Device, List<DriverCandidate>> candidates,
        CatalogFindings catalog,
        bool notCheckedWhenUnreachable) =>
        [.. devices.Select(d =>
        {
            var check = DriverRanker.Check(d, platform, candidates[d]);
            var error = catalog.Errors.GetValueOrDefault(d);
            bool later = error is SourceBusyException || (error is { IsUnreachable: true } && notCheckedWhenUnreachable);

            // WHY no error next to an update: the offer still stands, and an error would hide it.
            return error is null || later || check.Status == UpdateStatus.UpdateAvailable
                ? new DeviceResult(d, check, null, NotChecked: later) { Found = later ? candidates[d] : null }
                : new DeviceResult(d, null, error.Message, NotChecked: false);
        })];

    /// <summary>
    /// Looks up, in the Microsoft Update Catalog only, the devices <paramref name="previous"/> left "not checked" because
    /// the catalog asked to slow down. Every other result stays as it was. WHY not a whole new check: Windows
    /// Update and the PC maker's catalog already answered for these devices, and asking them again only takes time.
    /// The GUI calls this once the catalog can be asked again, so the user doesn't have to start anything.
    /// </summary>
    /// <param name="history">See <see cref="CheckAsync"/>.</param>
    /// <returns><paramref name="previous"/> with the looked-up devices re-ranked; devices the catalog still didn't answer
    /// for stay "not checked".</returns>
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
        using var catalog = NewCatalog(log);
        var found = await AskCatalogAsync(catalog, CatalogQueue(candidates.Keys, networkFirst: false), platform, history, progress, log, ct).ConfigureAwait(false);
        var windowsUpdate = new Findings();
        foreach (var (device, known) in candidates)
        {
            windowsUpdate.Of(device).AddRange(known.Where(c => c.Source == WindowsUpdateSource.SourceName));
            known.RemoveAll(c => c.Source == WindowsUpdateSource.SourceName);
        }

        found = await ResolveWindowsUpdateAsync(windowsUpdate, found, (id, version) => catalog.FindExactAsync(id, version, platform, ct), d => candidates[d], platform, history, log).ConfigureAwait(false);
        foreach (var (device, known) in candidates)
        {
            known.AddRange(windowsUpdate.Of(device));
            known.AddRange(found.Findings.Of(device));
        }

        // WHY a catalog that can't be reached counts as failed here: "not checked" is asked about again right away, for as
        // long as there is no connection.
        var run = Merge(previous, Results(candidates.Keys, platform, candidates, found, notCheckedWhenUnreachable: false));
        return run with
        {
            Notes = [.. run.Notes.Union(windowsUpdate.Notes, StringComparer.Ordinal).Union(found.Findings.Notes, StringComparer.Ordinal)],
            Failures = Merge(run.Failures, found.Findings.Failure),
            InternetWorks = run.InternetWorks || found.Reach == CatalogReach.Asked,
        };
    }

    /// <summary>
    /// The catalog's failure without the devices that are still to be looked up (<see cref="DeviceResult.CatalogPending"/>), null when
    /// none is left. WHY: the next round says what became of them, and they would count twice, or stay in the message after it succeeded.
    /// </summary>
    internal static SourceFailure? WithoutPending(SourceFailure failure, IEnumerable<DeviceResult> results, IReadOnlyDictionary<Device, SourceException> errors)
    {
        if (failure.Source != MicrosoftUpdateCatalogSource.SourceName)
        {
            return failure;
        }

        int left = results.Count(r => !r.CatalogPending && errors.ContainsKey(r.Device));
        return left > 0 ? failure with { Devices = left } : null;
    }

    /// <summary>The failures of the check with the one of a later round, which is about other devices of the same source.</summary>
    internal static IReadOnlyList<SourceFailure> Merge(IReadOnlyList<SourceFailure> earlier, SourceFailure? later)
    {
        if (later is null)
        {
            return earlier;
        }

        int before = earlier.Where(f => f.Source == later.Source).Sum(f => f.Devices);
        return [.. earlier.Where(f => f.Source != later.Source), later with { Devices = later.Devices + before }];
    }

    /// <summary>
    /// What the earlier check found for a device (<see cref="DeviceResult.Found"/>), or, when it was not kept, its best offer
    /// and every rejected candidate.
    /// </summary>
    internal static List<DriverCandidate> KnownCandidates(DeviceResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Found is { } found)
        {
            return [.. found];
        }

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

    /// <summary>
    /// The whole check in the place of its early results, which the user may have installed from or undone something since: a device
    /// they changed stays as it is now, and only gets an offer Windows Update has added for it.
    /// </summary>
    /// <param name="early">The early results as the check gave them.</param>
    /// <param name="shown">The same as they are on the screen now.</param>
    /// <param name="whole">The check with Windows Update's answer.</param>
    /// <param name="history">The install history as it is now.</param>
    public static CheckRun Complete(CheckRun early, CheckRun shown, CheckRun whole, TargetPlatform platform, InstallHistory? history)
    {
        ArgumentNullException.ThrowIfNull(early);
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(whole);
        if (ReferenceEquals(early.Results, shown.Results))
        {
            return whole;
        }

        var before = early.Results.ToDictionary(r => r.Device.InstanceId, StringComparer.OrdinalIgnoreCase);
        var after = whole.Results.ToDictionary(r => r.Device.InstanceId, StringComparer.OrdinalIgnoreCase);
        return whole with { Results = [.. shown.Results.Select(ResultOf)] };

        DeviceResult ResultOf(DeviceResult now)
        {
            // Appeared, or was made anew, since: the run has looked it up by itself.
            if (!after.TryGetValue(now.Device.InstanceId, out var result))
            {
                return now;
            }

            // WHY by reference: what a run or a rollback has touched got a result of its own. WHY not by the device: that one stays the
            // same when it could not be read after the run, and a driver Windows has just refused would be offered again.
            var was = before[now.Device.InstanceId];
            if (ReferenceEquals(now, was))
            {
                return result;
            }

            // WHY only what is new: the user, or Windows, has decided about the rest. WHY nothing after a rollback: a newer driver
            // is what was just undone.
            var added = KnownCandidates(result).Except(KnownCandidates(was)).ToList();
            if (added.Count == 0 || history?.Entries.LastOrDefault(e => string.Equals(e.DeviceInstanceId, now.Device.InstanceId, StringComparison.OrdinalIgnoreCase)) is { Result: InstallResult.RolledBack })
            {
                return now;
            }

            List<DriverCandidate> all = [.. KnownCandidates(now), .. WithoutRefused(now.Device, added, history, [])];
            var check = DriverRanker.Check(now.Device, platform, all);
            return check.Status == UpdateStatus.UpdateAvailable ? now with { Check = check, Error = null, Found = now.NotChecked ? all : null } : now;
        }
    }

    /// <summary>Instance IDs of the devices with an update in <paramref name="now"/> that had none in <paramref name="before"/>.</summary>
    public static IReadOnlySet<string> NewOffers(CheckRun before, CheckRun now)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(now);
        static IEnumerable<string> Offers(CheckRun run) => run.Results.Where(r => r.Status == DeviceStatus.UpdateAvailable).Select(r => r.Device.InstanceId);
        var added = Offers(now).ToHashSet(StringComparer.OrdinalIgnoreCase);
        added.ExceptWith(Offers(before));
        return added;
    }

    /// <summary>The previous results with <paramref name="newer"/> in the place of the same devices' old ones.</summary>
    internal static CheckRun Merge(CheckRun previous, IEnumerable<DeviceResult> newer)
    {
        var byDevice = newer.ToDictionary(r => r.Device);
        return previous with { Results = [.. previous.Results.Select(r => byDevice.GetValueOrDefault(r.Device, r))] };
    }

    /// <summary>
    /// The devices a driver check looks at, and the ones it leaves out. WHY GPUs are not looked up at all: they are
    /// never offered an INF driver (it would get out of step with the vendor's control panel software), so asking
    /// the catalog about them would be for nothing. The same goes for the devices installed with a GPU's
    /// package (AMD Crash Defender, the card's HDMI audio ...).
    /// WHY no firmware (<see cref="IsFirmware"/>): the Microsoft Update Catalog has BIOS updates as if they were drivers. One that
    /// fails can leave a PC that does not start, and no restore point or rollback takes it back.
    /// </summary>
    internal static (List<Device> Devices, IReadOnlyList<GpuDevice> Gpus, IReadOnlyList<Device> Components) Checkable(IReadOnlyList<Device> all)
    {
        var gpus = GpuDevices.Find(all);
        var components = GpuPackageComponents.Find(all);
        var componentIds = components.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var devices = all
            .Where(d => d.HardwareIds.Count > 0 && !GpuDevices.IsGpu(d) && !componentIds.Contains(d.InstanceId) && !IsFirmware(d))
            .ToList();
        return (devices, gpus, components);
    }

    /// <summary>
    /// The firmware of the PC or of a part of it. WHY by the bus too: a device without a driver can be without a class.
    /// </summary>
    private static bool IsFirmware(Device device) =>
        DeviceKinds.Of(device.ClassGuid) == DeviceKind.Firmware || device.InstanceId.StartsWith(@"UEFI\", StringComparison.OrdinalIgnoreCase);

    /// <param name="Failed">Windows Update didn't answer.</param>
    internal sealed record WindowsUpdateAnswer(Findings Findings, bool Failed)
    {
        /// <summary>See <see cref="CheckRun.WindowsUpdateDrivers"/>.</summary>
        public IReadOnlyDictionary<string, IReadOnlyList<WindowsUpdateDriver>> Drivers { get; init; } = new Dictionary<string, IReadOnlyList<WindowsUpdateDriver>>();
    }

    /// <summary>One Windows Update search covers every device; no per-device requests.</summary>
    /// <param name="allDevices">Every device of the PC: Windows Update has drivers for graphics cards too, which are not checked here.</param>
    private static async Task<WindowsUpdateAnswer> AskWindowsUpdateAsync(
        IReadOnlyList<Device> allDevices,
        List<Device> devices,
        TargetPlatform platform,
        InstallHistory? history,
        bool fromDump,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var found = new Findings();
        if (fromDump)
        {
            found.Notes.Add($"{WindowsUpdateSource.SourceName} skipped: it can only check the PC DYDUŚ runs on, not a saved dump.");
            return new WindowsUpdateAnswer(found, Failed: false);
        }

        progress?.Report(new WindowsUpdateStarted(devices.Count));
        var wua = new WindowsUpdateSource();
        var drivers = new Dictionary<string, IReadOnlyList<WindowsUpdateDriver>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await wua.SearchAsync(ct).ConfigureAwait(false);
            foreach (var device in devices)
            {
                found.Of(device).AddRange(WithoutRefused(device, await wua.FindCandidatesAsync(device, platform, ct).ConfigureAwait(false), history, found.Notes));
            }

            foreach (var device in allDevices)
            {
                if (await wua.UpdatesForAsync(device, ct).ConfigureAwait(false) is { Count: > 0 } updates)
                {
                    drivers[device.InstanceId] = updates;
                }
            }
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            progress?.Report(new WindowsUpdateFailed(ex.Message, found.Fail(WindowsUpdateSource.SourceName, ex, log)));
            return new WindowsUpdateAnswer(found, Failed: true);
        }

        found.Notes.AddRange(wua.SkippedTitles.Select(title => $"{WindowsUpdateSource.SourceName} offer skipped, no version in its title: {title}"));
        found.Notes.AddRange(wua.ExtensionTitles.Select(title => $"{WindowsUpdateSource.SourceName} offer skipped, an add-on and not a driver: {title}"));
        progress?.Report(new WindowsUpdateFinished(found.Devices.Count));
        return new WindowsUpdateAnswer(found, Failed: false) { Drivers = drivers };
    }

    /// <summary>
    /// Puts the catalog's package in the place of each Windows Update offer, and takes out the offers the catalog doesn't
    /// have. WHY: Windows Update names no download address, so its driver is always installed from the catalog. An offer
    /// that isn't there could only fail at the install, at every check again, and it hid what the catalog does have.
    /// An offer stays as it is when the catalog can't be asked now, and for a device without a working driver that nobody else has
    /// one for: there its failed install tells the user that Windows Update itself has a driver.
    /// </summary>
    /// <param name="findExact">See <see cref="MicrosoftUpdateCatalogSource.FindExactAsync"/>.</param>
    /// <param name="others">What the sources besides Microsoft's have for a device. WHY asked: an offer that can only fail must not hide one
    /// that goes in (seen with Intel's Bluetooth driver, in Windows Update weeks before the catalog had it).</param>
    /// <returns><paramref name="fromCatalog"/>, with the devices the catalog was too busy for among its errors, so that they
    /// are asked about again.</returns>
    internal static async Task<CatalogFindings> ResolveWindowsUpdateAsync(
        Findings windowsUpdate,
        CatalogFindings fromCatalog,
        Func<string, DriverVersion, Task<DriverCandidate?>> findExact,
        Func<Device, IReadOnlyList<DriverCandidate>> others,
        TargetPlatform platform,
        InstallHistory? history,
        Action<string>? log)
    {
        var busy = new ConcurrentDictionary<Device, SourceException>();
        var offers = windowsUpdate.Devices
            .SelectMany(d => windowsUpdate.Of(d).Select(c => (Device: d, Offer: DriverRanker.Check(d, platform, [c]).Best)))
            .Where(o => o.Offer is not null)
            .Select(o => (o.Device, Offer: o.Offer!))
            .ToList();
        var answers = await Task.WhenAll(offers.Select(async o =>
        {
            // WHY looked for only when it is not there already: the device's own lookup usually found the same driver.
            if (fromCatalog.Findings.Of(o.Device).Any(c => c.Version == o.Offer.Candidate.Version && DriverRanker.Check(o.Device, platform, [c]).Best is not null))
            {
                return (Known: true, Exact: null, Asked: true);
            }

            try
            {
                return (Known: false, Exact: await findExact(o.Offer.MatchedId, o.Offer.Candidate.Version).ConfigureAwait(false), Asked: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.Invoke($"Not known whether the catalog has {o.Offer.Candidate.Version} for {o.Device.DisplayName}: {ex.Message}");
                if (ex is SourceBusyException slowDown)
                {
                    busy.TryAdd(o.Device, slowDown);
                }

                return (Known: false, Exact: (DriverCandidate?)null, Asked: false);
            }
        })).ConfigureAwait(false);

        foreach (var ((device, offer), (known, exact, asked)) in offers.Zip(answers))
        {
            if (!asked)
            {
                continue;
            }

            bool goesIn = known || exact is not null || DriverRanker.Check(device, platform, [.. fromCatalog.Findings.Of(device), .. others(device)]).Best is not null;
            if (!goesIn && (device.Driver is null || device.ProblemCode is > 0))
            {
                continue;
            }

            windowsUpdate.Of(device).Remove(offer.Candidate);
            if (exact is not null)
            {
                windowsUpdate.Of(device).AddRange(WithoutRefused(device, [exact], history, windowsUpdate.Notes));
            }
            else if (!known)
            {
                windowsUpdate.Notes.Add($"{device.DisplayName}: {WindowsUpdateSource.SourceName} has {offer.Candidate.Version}, but the {MicrosoftUpdateCatalogSource.SourceName} does not, so only {WindowsUpdateSource.SourceName} itself can install it.");
            }
        }

        // WHY the lookup's own error first: it is the one the user would otherwise not see.
        return busy.IsEmpty
            ? fromCatalog
            : fromCatalog with { Errors = busy.Concat(fromCatalog.Errors).GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.Last().Value) };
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
    /// The PC maker's catalog for this model (Dell, HP, Lenovo, ASUS). A failure is a note, not a device error: the other sources
    /// still checked every device.
    /// </summary>
    /// <param name="allDevices">Every device of the dump, also those not checked here (GPUs): Lenovo's conditions ask
    /// whether a device is present at all.</param>
    /// <returns>Acer's driver pack for the model, when the PC is an Acer Acer lists (its catalog has no per-driver data).</returns>
    private static async Task<(Findings Findings, AcerPack? Pack)> AskOemCatalogAsync(
        SystemInfo system,
        IReadOnlyList<Device> allDevices,
        List<Device> devices,
        TargetPlatform platform,
        InstallHistory? history,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var found = new Findings();
        if (OemCatalogs.SourceFor(system) is not { } source)
        {
            return (found, null);
        }

        progress?.Report(new OemCatalogStarted(source));
        if (source == AcerCatalog.SourceName)
        {
            return (found, await AskAcerAsync(system, platform, found, progress, log, ct).ConfigureAwait(false));
        }

        OemCatalog? catalog;
        try
        {
            var deviceIds = allDevices.SelectMany(d => d.HardwareIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
            catalog = await OemCatalogs.LoadAsync(system, platform, deviceIds, log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            progress?.Report(new OemCatalogFailed(source, ex.Message, found.Fail(source, ex, log)));
            return (found, null);
        }

        progress?.Report(new OemCatalogFinished(source, catalog?.Model));
        if (catalog is null)
        {
            found.Notes.Add($"{source} lists no driver catalog for this model.");
            return (found, null);
        }

        if (catalog.NotRead is { } notRead)
        {
            // WHY a failure although there are drivers: some of the maker's are missing.
            found.Fail(source, new SourceException(notRead), log);
        }

        foreach (var device in devices)
        {
            var ids = DriverRanker.UsableIds(device).ToHashSet(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<DriverCandidate> listed = [.. catalog.Candidates.Where(c => c.HardwareIds.Any(ids.Contains))];
            AddMakers(found, device, source == AsusCatalog.SourceName ? AsusCatalog.OwnLine(device, listed) : listed, history);
        }

        return (found, null);
    }

    /// <summary>
    /// Adds what a maker's own list has for the device, without the packages an earlier attempt showed are not installed on it
    /// (<see cref="MakerRefusal"/>); for each of those a note.
    /// </summary>
    internal static void AddMakers(Findings found, Device device, IEnumerable<DriverCandidate> candidates, InstallHistory? history)
    {
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (history is not null && MakerRefusal.Find(history.Entries, device, candidate, DateTimeOffset.Now) is { } earlier)
            {
                // One note per package and device, even when the package lists the device more than once.
                if (skipped.Add(earlier.Source))
                {
                    found.Notes.Add(MakerRefused(earlier, device));
                }

                continue;
            }

            found.Of(device).Add(candidate);
        }
    }

    private static string MakerRefused(HistoryEntry earlier, Device device)
    {
        string why = earlier.Message ?? "no reason recorded";
        return earlier.UnusableIn is not null
            ? $"{earlier.Source} for {device.DisplayName} not offered for now: its package could not be used ({why}). It is tried again after a week or with a newer DYDUŚ."
            : earlier.Old.Version is null
                ? $"{earlier.Source} for {device.DisplayName} not offered again: an earlier attempt found no driver for it ({why})."
                : $"{earlier.Source} for {device.DisplayName} not offered again: an earlier attempt kept the current driver {earlier.Old.Version} ({why}).";
    }

    /// <summary>
    /// Intel's own list, only when the PC has a Wi-Fi or Bluetooth adapter or an NPU it may have a driver for. A failure is a note: the
    /// other sources check these devices too.
    /// </summary>
    private static async Task<Findings> AskIntelAsync(List<Device> devices, TargetPlatform platform, InstallHistory? history, Action<string>? log, CancellationToken ct)
    {
        var found = new Findings();
        var wireless = devices.Where(IntelDriverList.MayList).ToList();
        if (wireless.Count == 0)
        {
            return found;
        }

        IReadOnlyList<IntelListing> packages;
        try
        {
            packages = await IntelDriverList.FetchAsync(platform, log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            found.Fail(IntelDriverList.SourceName, ex, log);
            return found;
        }

        foreach (var device in wireless)
        {
            AddMakers(found, device, IntelDriverList.For(device, packages, platform), history);
            if (IntelDriverList.KindIsGone(device, packages, platform) is { } gone && found.Failure is null)
            {
                found.Fail(IntelDriverList.SourceName, gone, log);
            }
        }

        log?.Invoke($"{IntelDriverList.SourceName}: {packages.Count} packages; {string.Join(", ", found.Devices.Select(d => $"{d.DisplayName}: {found.Of(d).Max(c => c.Version)}"))}");
        return found;
    }

    /// <summary>
    /// AMD's chipset package, on an AMD desktop (<see cref="AmdChipset.Applies"/>). A failure is a note, not a device
    /// error: the other sources still checked every device.
    /// </summary>
    private static async Task<Findings> AskAmdChipsetAsync(
        IReadOnlyList<Device> allDevices,
        List<Device> devices,
        TargetPlatform platform,
        InstallHistory? history,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var found = new Findings();
        if (!AmdChipset.Applies(allDevices, platform, PowerInfo.ReadIsLaptop()))
        {
            return found;
        }

        // WHY elevated only: the package is unpacked by a task that runs as LocalSystem, and its cache is admin-only.
        // The background check (standard user) leaves it out.
        if (!Elevation.IsElevated())
        {
            found.Notes.Add($"{AmdChipsetPage.SourceName} not checked: it is checked only when {ProductInfo.Name} runs as administrator.");
            return found;
        }

        progress?.Report(new AmdChipsetStarted());
        AmdChipsetPackage package;
        try
        {
            package = await AmdChipset.PrepareAsync(platform, progress, log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            progress?.Report(new AmdChipsetFailed(ex.Message, found.Fail(AmdChipsetPage.SourceName, ex, log)));
            return found;
        }

        int offers = 0;
        foreach (var device in devices)
        {
            if (history is not null && MakerRefusal.Find(history.Entries, device, package.Template, DateTimeOffset.Now) is { } earlier)
            {
                found.Notes.Add(MakerRefused(earlier, device));
                continue;
            }

            if (AmdChipset.Choose(package, device, platform, out _) is { } choice)
            {
                found.Of(device).Add(choice.Offer.Candidate);
                offers++;
            }
            else if (AmdChipset.Updates(package, device, platform) > 1)
            {
                found.Notes.Add($"{AmdChipsetPage.SourceName} {package.Revision} has more than one newer driver for {device.DisplayName}; AMD's setup picks one by processor, so {ProductInfo.Name} offers none.");
            }
        }

        log?.Invoke($"{AmdChipsetPage.SourceName}: {package.Infs.Count} INFs, an update for {offers} devices");
        progress?.Report(new AmdChipsetFinished(package.Revision, offers));
        return found;
    }

    /// <summary>
    /// Realtek's LAN driver page, only when the PC has a Realtek PCIe network adapter. A failure is a note: the other
    /// sources check the device too.
    /// </summary>
    private static async Task<(IReadOnlyList<RealtekLanNote> Newer, Findings Findings)> AskRealtekLanAsync(
        List<Device> devices, Action<string>? log, CancellationToken ct)
    {
        var findings = new Findings();
        var lan = devices.Where(RealtekLan.IsRealtekLan).ToList();
        if (lan.Count == 0)
        {
            return ([], findings);
        }

        IReadOnlyList<RealtekLanRelease> releases;
        try
        {
            releases = await RealtekLanPage.FetchAsync(log, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            // WHY only a note: see CheckRun.Failures.
            log?.Invoke($"{RealtekLanPage.SourceName}: {ex}");
            findings.Notes.Add($"{RealtekLanPage.SourceName} failed: {ex.Message}");
            return ([], findings);
        }

        var found = RealtekLan.Compare(lan, releases);
        log?.Invoke($"{RealtekLanPage.SourceName}: {string.Join(", ", releases.Select(RealtekLan.Describe))}; newer for {found.Count} of {lan.Count} devices");
        return (found, findings);
    }

    private static async Task<AcerPack?> AskAcerAsync(
        SystemInfo system, TargetPlatform platform, Findings found, IProgress<CheckEvent>? progress, Action<string>? log, CancellationToken ct)
    {
        try
        {
            var pack = await AcerPacks.FindAsync(system, platform, log, ct).ConfigureAwait(false);
            progress?.Report(new OemCatalogFinished(AcerCatalog.SourceName, pack?.Model));
            found.Notes.Add(pack is null
                ? $"{AcerCatalog.SourceName} lists no driver pack for this model."
                : $"{AcerCatalog.SourceName} has a driver pack for the {pack.Model} ({pack.Date:yyyy-MM-dd}, Windows {pack.Release}). Checking it downloads the whole pack (about 2 GB).");
            return pack;
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            progress?.Report(new OemCatalogFailed(AcerCatalog.SourceName, ex.Message, found.Fail(AcerCatalog.SourceName, ex, log)));
            return null;
        }
    }

    /// <summary>
    /// The devices to look up in the Microsoft Update Catalog, in the order they are asked about. WHY also those another
    /// source has an offer for: a PC maker's offer is provisional (at the install the package's own INF decides), a
    /// Windows Update one names no download, and the catalog may have a newer driver than either.
    /// </summary>
    /// <param name="networkFirst">
    /// For a saved list: it usually comes from a PC without internet, and its network driver is the one that matters if the
    /// catalog asks to slow down halfway. The sort is stable, so the usual order stays within each group.
    /// </param>
    internal static List<Device> CatalogQueue(IEnumerable<Device> devices, bool networkFirst) =>
        [.. MicrosoftUpdateCatalogSource.LookupOrder(devices).OrderBy(d => !(networkFirst && NetworkAdapters.IsNetworkAdapter(d)))];

    /// <summary>Looks up every device of <paramref name="queue"/> in the Microsoft Update Catalog, side by side.</summary>
    private static async Task<CatalogFindings> AskCatalogAsync(
        MicrosoftUpdateCatalogSource catalog,
        List<Device> queue,
        TargetPlatform platform,
        InstallHistory? history,
        IProgress<CheckEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        var found = new Findings();
        var errors = new Dictionary<Device, SourceException>();
        if (queue.Count == 0)
        {
            return new CatalogFindings(found, errors, CatalogReach.NotAsked);
        }

        progress?.Report(new CatalogStarted(queue.Count));
        int done = 0;
        var order = new Lock();
        IReadOnlyDictionary<Device, CatalogLookup> lookups;
        try
        {
            lookups = await catalog.FindAsync(
                queue,
                platform,
                (device, candidate) => history is not null && CatalogRefusal.Find(history.Entries, device, candidate) is not null,
                device =>
                {
                    // WHY a lock: the devices finish on several threads, and the numbers must be reported in order.
                    lock (order)
                    {
                        done++;
                        progress?.Report(new CatalogProgressed(done, queue.Count, device.DisplayName));
                    }
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFailure(ex, ct))
        {
            log?.Invoke($"{MicrosoftUpdateCatalogSource.SourceName}: unexpected error: {ex}");
            var error = ex as SourceException ?? new SourceException($"The check ended with an error of its own: {ex.Message}", ex);
            lookups = queue.ToDictionary(d => d, _ => new CatalogLookup([], error));
        }

        foreach (var (device, lookup) in lookups)
        {
            found.Of(device).AddRange(WithoutRefused(device, lookup.Candidates, history, found.Notes));
            if (lookup.Error is { } error)
            {
                errors[device] = error;
                log?.Invoke($"Catalog lookup not complete for {device.DisplayName}: {error.Message}");
            }
        }

        var failed = errors.Values.Where(e => e is not SourceBusyException).ToList();
        if (failed.Count > 0)
        {
            // The most common reason, when there is more than one.
            found.Fail(MicrosoftUpdateCatalogSource.SourceName, failed.GroupBy(ProblemOf).MaxBy(g => g.Count())!.First(), log, failed.Count);
        }

        int later = errors.Count - failed.Count;
        progress?.Report(new CatalogFinished(queue.Count - errors.Count, later, found.Failure));
        var reach = catalog.Answered ? CatalogReach.Asked : errors.Values.Any(e => e.IsUnreachable) ? CatalogReach.Unreachable : CatalogReach.NotAsked;
        return new CatalogFindings(found, errors, reach);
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
}
