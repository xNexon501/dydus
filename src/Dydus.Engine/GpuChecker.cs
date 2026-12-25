using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Sources;
using Dydus.Sources.Gpu;
using Dydus.Sources.Intel;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>Which release channel to look up per vendor.</summary>
public sealed record GpuChannels(GpuChannel Nvidia = GpuChannel.GameReady, GpuChannel Amd = GpuChannel.Recommended)
{
    /// <summary>Intel has one channel, <see cref="GpuChannel.Whql"/>.</summary>
    /// <exception cref="ArgumentException">A vendor without a source.</exception>
    public GpuChannel For(GpuVendor vendor) => vendor switch
    {
        GpuVendor.Nvidia => Nvidia,
        GpuVendor.Amd => Amd,
        GpuVendor.Intel => GpuChannel.Whql,
        _ => throw new ArgumentException($"No driver source for {vendor} graphics.", nameof(vendor)),
    };
}

/// <summary>One GPU and what its vendor offers for it.</summary>
/// <param name="Offer">The vendor's newest package on the channel; null when there is none or the lookup failed.</param>
/// <param name="State">Null when there is no offer.</param>
/// <param name="AmdReleaseVersion">AMD only: the installed release from the driver key, see <see cref="GpuUpdateRule"/>.</param>
/// <param name="Error">Why there is no answer (lookup failed, vendor not supported).</param>
/// <param name="EarlierAttempt">With <see cref="GpuUpdateState.NotAnUpdateForThisCard"/>: the history entry of the attempt that showed it.</param>
public sealed record GpuCheck(GpuDevice Gpu, GpuChannel? Channel, GpuDriverOffer? Offer, GpuUpdateState? State, string? AmdReleaseVersion, string? Error, HistoryEntry? EarlierAttempt = null)
{
    /// <summary>AMD only: the installed release as AMD names it (<c>26.11.2</c>), only to show. Null when its driver doesn't say.</summary>
    public string? AmdVersion { get; init; }

    /// <summary>With <see cref="Error"/>: who gave nothing and why. Null when the card itself is the reason.</summary>
    public SourceFailure? Failure { get; init; }

    /// <summary>With <see cref="Failure"/>: false when Windows saw no internet connection then.</summary>
    public bool MayHaveInternet { get; init; } = true;

    /// <summary>The user changed the channel and the vendor was not asked about it yet: no offer, but nothing failed either.</summary>
    public bool NotChecked { get; init; }

    /// <summary>
    /// The other cards (instance IDs) that get this package too when it is installed: NVIDIA's cards it is for as well, or may be
    /// when their lookup failed, and AMD's cards of the same model.
    /// </summary>
    public IReadOnlyList<string> PackageAlsoFor { get; init; } = [];

    /// <summary>
    /// Intel: nothing to install was found, but Intel's own newest package is left out for now because it could not be used within
    /// the last week. Then the card is not "up to date".
    /// </summary>
    public HistoryEntry? LeftOut { get; init; }

    /// <summary>With <see cref="GpuUpdateState.OtherCardInTheWay"/>: that card's name.</summary>
    public string? InTheWay { get; init; }

    /// <summary>The offer may be installed: an update, or the vendor's package for a card without its vendor's driver.</summary>
    public bool HasUpdate => Offer is not null && Offered(State);

    /// <summary>States in which the vendor's package is offered.</summary>
    public static bool Offered(GpuUpdateState? state) => state is GpuUpdateState.UpdateAvailable or GpuUpdateState.NotInstalled;
}

/// <summary>Finds the GPUs among scanned devices and asks each vendor for its newest package.</summary>
public static class GpuChecker
{
    /// <summary>Value in the AMD GPU's driver key that holds the installed release (dev PC: <c>25.10.45.29-261112a-...</c>).</summary>
    public const string AmdReleaseValue = "ReleaseVersion";

    /// <summary>Value next to it with the version AMD shows people (dev PC: <c>26.11.2</c>).</summary>
    public const string AmdVersionValue = "RadeonSoftwareVersion";

    /// <param name="history">The install history, to leave out releases an earlier attempt showed are no update (see
    /// <see cref="EarlierRefusal"/>); null when it can't be read (not elevated).</param>
    public static Task<IReadOnlyList<GpuCheck>> CheckAsync(IReadOnlyList<Device> devices, GpuChannels channels, InstallHistory? history, Action<string>? log, CancellationToken ct) =>
        CheckAsync(devices, () => (SystemInfoReader.Read(), PowerInfo.IsLaptop()), InstalledAmd, channels, history, log, ct);

    /// <summary>
    /// The graphics cards of a PC without internet, from its saved list. NVIDIA and AMD cards of a list that
    /// <see cref="NeedsNewList"/> come back as <see cref="GpuCheck.NotChecked"/>.
    /// </summary>
    public static async Task<IReadOnlyList<GpuCheck>> CheckListAsync(HardwareDump list, GpuChannels channels, Action<string>? log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(channels);
        var facts = list.Graphics;
        var cards = GpuDevices.Find(list.Devices);
        var known = cards.Where(c => facts is not null || c.Vendor == GpuVendor.Intel).ToList();
        var checks = await CheckAsync(
            [.. known.Select(c => c.Device)],
            () => (list.System, facts?.Laptop ?? false),
            device => facts?.AmdOf(device.InstanceId) is { } amd ? new(amd.Build, amd.Version) : default,
            channels,
            history: null,
            log,
            ct).ConfigureAwait(false);
        return known.Count == cards.Count ? checks
            : WithOtherCards([.. checks, .. cards.Except(known).Select(c => new GpuCheck(c, channels.For(c.Vendor), null, null, null, null) { NotChecked = true })]);
    }

    /// <summary>
    /// Whether the list was saved by a DYDUŚ that did not note what NVIDIA's and AMD's lookups need, and the PC has such a card.
    /// WHY not guessed: a desktop package on a laptop, or a driver older than the installed one, would only be found out on the PC
    /// without internet.
    /// </summary>
    public static bool NeedsNewList(HardwareDump list)
    {
        ArgumentNullException.ThrowIfNull(list);
        return list.Graphics is null && GpuDevices.Find(list.Devices).Any(g => g.Vendor is GpuVendor.Nvidia or GpuVendor.Amd);
    }

    /// <summary>What <see cref="CheckListAsync"/> needs to know about this PC's cards.</summary>
    internal static GraphicsFacts FactsOf(IReadOnlyList<Device> devices) => new()
    {
        Laptop = PowerInfo.IsLaptop(),
        Amd = [.. GpuDevices.Find(devices)
            .Where(g => g.Vendor == GpuVendor.Amd)
            .Select(g => new AmdInstalled(g.Device.InstanceId, AmdReleaseOf(g.Device), AmdVersionOf(g.Device)))
            .Where(a => a.Build is not null || a.Version is not null)],
    };

    /// <summary>
    /// The cards of this PC compared with the drivers of an offline folder. A card the folder has nothing for is
    /// <see cref="GpuCheck.NotChecked"/>: whether its maker has a newer driver is not known here.
    /// </summary>
    /// <param name="offerFor">The folder's NVIDIA or AMD installer for a card.</param>
    /// <param name="packages">The folder's packages that are no maker's installer; Intel's graphics drivers are among them.</param>
    /// <param name="amd">For tests; null reads what the card's driver says.</param>
    internal static IReadOnlyList<GpuCheck> CheckFolder(
        IReadOnlyList<GpuDevice> cards,
        Func<GpuDevice, GpuDriverOffer?> offerFor,
        IReadOnlyList<DriverCandidate> packages,
        TargetPlatform platform,
        InstallHistory? history,
        Func<Device, AmdNow>? amd = null)
    {
        amd ??= InstalledAmd;
        return WithOtherCards([.. cards.Select(gpu =>
        {
            var now = gpu.Vendor == GpuVendor.Amd ? amd(gpu.Device) : default;
            var check = gpu.Vendor == GpuVendor.Intel ? IntelCheck(gpu, DriverRanker.Check(gpu.Device, platform, packages), history)
                : offerFor(gpu) is { } offer ? Evaluate(gpu, offer.Channel, offer, history, now.Build)
                : null;
            return (check is { Offer: not null } ? check : new GpuCheck(gpu, null, null, null, null, null) { NotChecked = true })
                with { AmdVersion = now.Version, AmdReleaseVersion = now.Build };
        })]);
    }

    /// <summary>What an AMD card's driver says about itself; both null when it says nothing.</summary>
    internal readonly record struct AmdNow(string? Build, string? Version);

    private static AmdNow InstalledAmd(Device device) => new(AmdReleaseOf(device), AmdVersionOf(device));

    /// <param name="pc">The PC the devices belong to; only asked when there is a card.</param>
    private static async Task<IReadOnlyList<GpuCheck>> CheckAsync(
        IReadOnlyList<Device> devices,
        Func<(SystemInfo System, bool Laptop)> pc,
        Func<Device, AmdNow> amdNow,
        GpuChannels channels,
        InstallHistory? history,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(channels);
        var gpus = GpuDevices.Find(devices);
        if (gpus.Count == 0)
        {
            return [];
        }

        var (system, laptop) = pc();
        using var nvidia = new NvidiaSource(system.OsBuild, laptop, log);
        using var amd = new AmdSource(log);
        MicrosoftUpdateCatalogSource? catalog = null;
        Task<IntelAnswer>? intel = null;
        try
        {
            var checks = new List<GpuCheck>(gpus.Count);
            foreach (var gpu in gpus)
            {
                if (gpu.Vendor == GpuVendor.Intel)
                {
                    catalog ??= new MicrosoftUpdateCatalogSource(ResponseCache.Default("microsoft-catalog"), CatalogPace.Shared, log);
                    var platform = TargetPlatform.FromSystemInfo(system);
                    intel ??= platform is null ? Task.FromResult(new IntelAnswer([], null)) : AskIntelAsync(platform, log, ct);
                    checks.Add(await CheckIntelAsync(catalog, intel, gpu, platform, history, log, ct).ConfigureAwait(false));
                    continue;
                }

                IGpuDriverSource source = gpu.Vendor == GpuVendor.Nvidia ? nvidia : amd;
                var now = gpu.Vendor == GpuVendor.Amd ? amdNow(gpu.Device) : default;
                var check = await CheckOneAsync(source, gpu, channels.For(gpu.Vendor), history, now.Build, ct).ConfigureAwait(false);

                // WHY the release also when the lookup failed: a card of the same model is compared with it (WithOtherCards).
                checks.Add(check with { AmdVersion = now.Version, AmdReleaseVersion = now.Build });
            }

            return WithOtherCards(checks);
        }
        finally
        {
            catalog?.Dispose();
        }
    }

    /// <summary>The version of the AMD card's driver as AMD writes it, or null when the driver doesn't say.</summary>
    internal static string? AmdVersionOf(Device device) => AmdRelease.MarketingVersion(DriverKey.ReadString(device.InstanceId, AmdVersionValue));

    /// <summary>The internal build of the AMD card's driver, or null when the driver doesn't say.</summary>
    internal static string? AmdReleaseOf(Device device) => DriverKey.ReadString(device.InstanceId, AmdReleaseValue);

    /// <summary>
    /// Intel's page that finds the right driver for the PC, shown when neither the catalog nor Intel's list has one. WHY only a
    /// link: for graphics before 2015 Intel lists other kinds of packages, or none.
    /// </summary>
    public static readonly Uri IntelDriverPage = new("https://www.intel.com/content/www/us/en/support/detect.html");

    /// <summary>
    /// Whether to point the user to <see cref="IntelDriverPage"/>: an Intel GPU that no source has a driver for. WHY not for a laptop
    /// maker's driver: Intel's tool would replace it with Intel's generic one.
    /// </summary>
    public static bool PointsToIntel(GpuCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return check.Gpu.Vendor == GpuVendor.Intel
            && check is { Error: null, Offer: null, NotChecked: false };
    }

    /// <summary>What Intel's own list has, or why it could not be read.</summary>
    internal sealed record IntelAnswer(IReadOnlyList<IntelListing> Packages, SourceException? Error);

    private static async Task<IntelAnswer> AskIntelAsync(TargetPlatform platform, Action<string>? log, CancellationToken ct)
    {
        try
        {
            return new IntelAnswer(await IntelDriverList.FetchAsync(platform, log, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (UpdateChecker.IsFailure(ex, ct))
        {
            log?.Invoke($"{IntelDriverList.SourceName}: {ex}");
            return new IntelAnswer([], ex as SourceException ?? new SourceException(ex.Message, ex));
        }
    }

    /// <summary>Intel: the packages of the Microsoft Update Catalog and of Intel's own list for the GPU, ranked like a driver from the Drivers list.</summary>
    private static async Task<GpuCheck> CheckIntelAsync(
        MicrosoftUpdateCatalogSource catalog,
        Task<IntelAnswer> intel,
        GpuDevice gpu,
        TargetPlatform? platform,
        InstallHistory? history,
        Action<string>? log,
        CancellationToken ct)
    {
        if (platform is null)
        {
            return new GpuCheck(gpu, GpuChannel.Whql, null, null, null, "this Windows architecture is not supported");
        }

        var lookup = (await catalog.FindAsync([gpu.Device], platform, leaveOut: null, searched: null, ct).ConfigureAwait(false))[gpu.Device];
        var list = await intel.ConfigureAwait(false);
        return IntelCheck(gpu, platform, lookup, list.Error is null ? list with { Error = IntelDriverList.KindIsGone(gpu.Device, list.Packages, platform) } : list, history, log);
    }

    /// <summary>
    /// What the two answers mean for the card. Left out are packages of Intel's list that failed a check in the last week, and, as long
    /// as something else is left, what Windows already kept out: ranked together either would hide the other source's driver at every check.
    /// </summary>
    internal static GpuCheck IntelCheck(GpuDevice gpu, TargetPlatform platform, CatalogLookup catalog, IntelAnswer intel, InstallHistory? history, Action<string>? log)
    {
        var device = gpu.Device;
        HistoryEntry? leftOut = null;
        var candidates = catalog.Candidates.ToList();
        foreach (var candidate in IntelDriverList.For(device, intel.Packages, platform))
        {
            var unusable = history is not null && MakerRefusal.Find(history.Entries, device, candidate, DateTimeOffset.Now) is { UnusableIn: not null } entry ? entry : null;
            log?.Invoke($"{IntelDriverList.SourceName}: {device.DisplayName}: {candidate.Version} for {string.Join(", ", candidate.HardwareIds)}{(unusable is null ? "" : ", left out: its package could not be used in the last week")}");
            if (unusable is null)
            {
                candidates.Add(candidate);
            }

            leftOut ??= unusable;
        }

        var check = DriverRanker.Check(device, platform, history is null ? candidates : candidates.Where(c =>
            CatalogRefusal.Find(history.Entries, device, c) is null && (c.Download is null || MakerRefusal.Find(history.Entries, device, c, DateTimeOffset.Now) is null)));
        if (check.Best is null)
        {
            check = DriverRanker.Check(device, platform, candidates);
        }

        if (intel.Error is not null)
        {
            log?.Invoke($"{IntelDriverList.SourceName} failed: {intel.Error.Message}");
        }

        // WHY Intel's general driver is not enough when the catalog failed: the catalog may have the one made for this very board, and
        // that would be a downgrade once the general one is in.
        bool general = check.Best is { Candidate.ExactIds: true } best && !best.MatchedId.Contains("&SUBSYS_", StringComparison.OrdinalIgnoreCase);
        if (catalog.Error is { } failed && (general || check.Best is null))
        {
            return Failed(gpu, GpuChannel.Whql, MicrosoftUpdateCatalogSource.SourceName, failed);
        }

        // WHY also when something was found: an older driver from one source doesn't make the card "up to date" while the one that
        // failed may have the newer one.
        return check.Best is not null ? IntelCheck(gpu, check, history)
            : intel.Error is not null ? Failed(gpu, GpuChannel.Whql, IntelDriverList.SourceName, intel.Error)
            : leftOut is not null ? new GpuCheck(gpu, GpuChannel.Whql, null, null, null, null) { LeftOut = leftOut }
            : IntelCheck(gpu, check, history);
    }

    private static GpuCheck IntelCheck(GpuDevice gpu, DeviceUpdateCheck check, InstallHistory? history)
    {
        if (IntelOffer.From(check) is not { } found)
        {
            return new GpuCheck(gpu, GpuChannel.Whql, null, null, null, null);
        }

        // WHY the history here too: Windows may rank the package's INF as not better than the installed driver; the
        // run then records KeptCurrent, and offering the same driver again would end the same way.
        var earlier = GpuCheck.Offered(found.State) && history is not null ? EarlierRefusal.Find(history.Entries, gpu.Device, found.Offer) : null;
        return earlier is null
            ? new GpuCheck(gpu, GpuChannel.Whql, found.Offer, found.State, null, null)
            : new GpuCheck(gpu, GpuChannel.Whql, found.Offer, GpuUpdateState.NotAnUpdateForThisCard, null, null, earlier);
    }

    /// <summary>
    /// Compares an offer with the GPU as it is now (a fresh scan entry and a fresh read of the driver key). WHY a
    /// separate step: the update runs it again right before installing, since the driver may have changed meanwhile.
    /// </summary>
    public static GpuCheck Evaluate(GpuDevice gpu, GpuChannel channel, GpuDriverOffer offer, InstallHistory? history)
    {
        ArgumentNullException.ThrowIfNull(gpu);
        return Evaluate(gpu, channel, offer, history, gpu.Vendor == GpuVendor.Amd ? AmdReleaseOf(gpu.Device) : null);
    }

    /// <param name="release">AMD only: the installed release.</param>
    private static GpuCheck Evaluate(GpuDevice gpu, GpuChannel channel, GpuDriverOffer offer, InstallHistory? history, string? release)
    {
        ArgumentNullException.ThrowIfNull(offer);
        var state = GpuUpdateRule.Evaluate(offer, gpu.Device, release);
        var earlier = GpuCheck.Offered(state) && history is not null ? EarlierRefusal.Find(history.Entries, gpu.Device, offer) : null;
        return earlier is null
            ? new GpuCheck(gpu, channel, offer, state, release, null)
            : new GpuCheck(gpu, channel, offer, GpuUpdateState.NotAnUpdateForThisCard, release, null, earlier);
    }

    /// <summary>
    /// The cards that get the driver of <paramref name="check"/> too although nobody chose them: NVIDIA's setup leaves none out,
    /// and Windows no AMD card of the same model. WHY for the question before the install: no driver changes without the user
    /// knowing it.
    /// </summary>
    /// <param name="all">All cards of the PC.</param>
    /// <param name="chosen">The cards of the run; those are in the question anyway.</param>
    public static IReadOnlyList<GpuDevice> AlsoUpdated(GpuCheck check, IEnumerable<GpuCheck> all, IReadOnlyCollection<GpuCheck> chosen)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(chosen);
        return check.Offer is not { } offer ? [] : [.. all
            .Where(c => IsAlsoFor(offer, check, c)
                && !chosen.Any(i => SameCard(i, c))
                && GpuUpdateRule.Evaluate(offer, c.Gpu.Device, c.AmdReleaseVersion) is GpuUpdateState.UpdateAvailable or GpuUpdateState.NotInstalled)
            .Select(c => c.Gpu)];
    }

    /// <summary>
    /// The checks with what an install would do to the other cards (NVIDIA's setup to every NVIDIA card, Windows to every AMD card
    /// of one model): an offer that would put an older driver on one of them, or replace one from the PC's maker, is no longer
    /// offered. WHY found here and not only by the install: the package has about 1 GB.
    /// </summary>
    internal static IReadOnlyList<GpuCheck> WithOtherCards(IReadOnlyList<GpuCheck> checks) => [.. checks.Select(c =>
    {
        if (c.Offer is not { } offer || checks.Where(o => IsAlsoFor(offer, c, o)).ToList() is not { Count: > 0 } others)
        {
            return c;
        }

        var check = c with { PackageAlsoFor = [.. others.Select(o => o.Gpu.Device.InstanceId)] };
        return check.HasUpdate && others.Find(o => !MayGet(offer, o)) is { } other
            ? check with { State = GpuUpdateState.OtherCardInTheWay, InTheWay = other.Gpu.Device.DisplayName }
            : check;
    })];

    /// <summary>Whether <paramref name="other"/> gets its driver with an install of <paramref name="check"/>: one tick and one download for both.</summary>
    /// <remarks>WHY the file and not the version: GeForce and professional cards get different packages of one version.</remarks>
    public static bool GoesInWith(GpuCheck check, GpuCheck other)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(other);
        return check.HasUpdate
            && other.HasUpdate
            && check.Offer!.DownloadUrl == other.Offer!.DownloadUrl
            && check.PackageAlsoFor.Contains(other.Gpu.Device.InstanceId, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether the card can be ticked among a scan's results, to go in with the drivers. WHY not an NVIDIA card next to one that
    /// NVIDIA has another file for, or none: both run on one driver service (<c>nvlddmkm</c>), so two setups in a row could each
    /// change the other one's card. The Graphics card tab still installs them one at a time.
    /// </summary>
    /// <param name="all">The graphics cards of the PC.</param>
    public static bool CanTickInScan(GpuCheck check, IEnumerable<GpuDevice> all)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(all);
        string own = check.Gpu.Device.InstanceId;
        return check.Gpu.Vendor != GpuVendor.Nvidia || all
            .Where(g => g.Vendor == GpuVendor.Nvidia && !string.Equals(g.Device.InstanceId, own, StringComparison.OrdinalIgnoreCase))
            .All(g => check.PackageAlsoFor.Contains(g.Device.InstanceId, StringComparer.OrdinalIgnoreCase));
    }

    /// <remarks>WHY the earlier attempt too: it showed that the package is no update for that card, which its release number does not say.</remarks>
    private static bool MayGet(GpuDriverOffer offer, GpuCheck other) =>
        other.State != GpuUpdateState.NotAnUpdateForThisCard && GpuUpdateRule.MayGetWithAnother(offer, other.Gpu.Device, other.AmdReleaseVersion);

    /// <summary>
    /// Whether an install of the package offered for <paramref name="check"/> puts a driver on <paramref name="other"/> too. WHY
    /// NVIDIA by the file: for a card it is not for (an older one, a professional one) NVIDIA offers another file or none, and the
    /// setup leaves that card alone. Not known is not "none". WHY AMD by the model: Windows installs on every card with the ID.
    /// </summary>
    private static bool IsAlsoFor(GpuDriverOffer offer, GpuCheck check, GpuCheck other) => !SameCard(check, other) && offer.Vendor switch
    {
        GpuVendor.Nvidia => other.Gpu.Vendor == GpuVendor.Nvidia
            && (other.Offer is { } its ? its.DownloadUrl == offer.DownloadUrl : other.Error is not null || other.NotChecked),
        GpuVendor.Amd => GpuDevices.AreTwins(check.Gpu, other.Gpu),
        _ => false,
    };

    private static bool SameCard(GpuCheck a, GpuCheck b) => string.Equals(a.Gpu.Device.InstanceId, b.Gpu.Device.InstanceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The cards after a run, without asking their makers again. WHY all of them and not only the ones that were installed: an
    /// install can change other cards too (<see cref="WithOtherCards"/>), and an old "update available" would download 1 GB for
    /// nothing.
    /// </summary>
    /// <param name="checks">The cards as they were checked.</param>
    /// <param name="installed">The checks the run went by; each takes the place of the one in <paramref name="checks"/>.</param>
    /// <param name="entries">What came of the run, or of a rollback.</param>
    /// <param name="now">The devices after it; null when they can't be read, then the entries alone say what was installed.</param>
    public static IReadOnlyList<GpuCheck> AfterRun(IReadOnlyList<GpuCheck> checks, IReadOnlyList<GpuCheck> installed, IReadOnlyList<HistoryEntry> entries, IReadOnlyList<Device>? now, InstallHistory history)
    {
        ArgumentNullException.ThrowIfNull(checks);
        ArgumentNullException.ThrowIfNull(installed);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(history);
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        return WithOtherCards([.. checks.Select(c =>
        {
            string id = c.Gpu.Device.InstanceId;
            var chosen = installed.FirstOrDefault(i => Same(i.Gpu.Device.InstanceId, id));
            var check = chosen ?? c;
            var present = now?.FirstOrDefault(d => Same(d.InstanceId, id));
            if (entries.FirstOrDefault(e => e.Option is null && Same(e.DeviceInstanceId, id)) is { } entry)
            {
                return After(check, entry, present, wasOffered: chosen is not null || entry.Source == check.Offer?.Name, history);
            }

            // WHY only when its driver changed: otherwise what the check said still holds, unless it was about another card.
            return check.State == GpuUpdateState.OtherCardInTheWay ? Again(check, present ?? check.Gpu.Device, history)
                : present is null || present.Driver?.Version == check.Gpu.Device.Driver?.Version ? check
                : Again(check, present, history);
        })]);
    }

    private static GpuCheck After(GpuCheck check, HistoryEntry entry, Device? now, bool wasOffered, InstallHistory history)
    {
        var device = RunAftermath.DeviceAfter(entry, check.Gpu.Device, now);
        if (GpuUpdateRule.HasNoVendorDriver(now ?? check.Gpu.Device) && !GpuUpdateRule.HasNoVendorDriver(device))
        {
            // WHY the maker as the name: until the restart Windows names the card after its own basic driver.
            device = device with { FriendlyName = check.Gpu.Vendor == GpuVendor.Nvidia ? "NVIDIA" : check.Gpu.Vendor == GpuVendor.Amd ? "AMD" : "Intel" };
        }

        var next = check with { Gpu = check.Gpu with { Device = device } };
        return entry.Result switch
        {
            InstallResult.Installed or InstallResult.RebootRequired when !wasOffered => Again(check, device, history),
            InstallResult.Installed or InstallResult.RebootRequired => next with
            {
                State = GpuUpdateState.UpToDate,
                AmdVersion = check.Gpu.Vendor == GpuVendor.Amd ? check.Offer!.Version : null,
                AmdReleaseVersion = check.Gpu.Vendor == GpuVendor.Amd ? check.Offer!.InternalBuild : null,
            },
            InstallResult.KeptCurrent => next with { State = GpuUpdateState.NotAnUpdateForThisCard, EarlierAttempt = entry },
            InstallResult.RolledBack => Again(check, device, history),
            _ => next,
        };
    }

    /// <summary>The same offer for the card as it is now.</summary>
    private static GpuCheck Again(GpuCheck check, Device device, InstallHistory history)
    {
        var gpu = check.Gpu with { Device = device };

        // WHY not compared: an Intel offer without a package was only shown, the ranking had refused it for the driver the card had then.
        return check is { Offer: { Vendor: GpuVendor.Intel, Package: null } } ? new GpuCheck(gpu, check.Channel, null, null, null, null) { NotChecked = true }
            : check is { Offer: { } offer, Channel: { } channel }
            ? Evaluate(gpu, channel, offer, history) with { AmdVersion = gpu.Vendor == GpuVendor.Amd ? AmdVersionOf(device) : null }
            : check with { Gpu = gpu };
    }

    /// <param name="source">Who was asked.</param>
    private static GpuCheck Failed(GpuDevice gpu, GpuChannel channel, string source, Exception error)
    {
        var problem = UpdateChecker.ProblemOf(error);
        return new(gpu, channel, null, null, null, error.Message)
        {
            Failure = new SourceFailure(source, problem) { Cause = ErrorCauses.Of(error), Technical = ErrorDetails.Of(error) },
            MayHaveInternet = problem != SourceProblem.NoAnswer || Connectivity.MayHaveInternet(),
        };
    }

    private static async Task<GpuCheck> CheckOneAsync(IGpuDriverSource source, GpuDevice gpu, GpuChannel channel, InstallHistory? history, string? amdRelease, CancellationToken ct)
    {
        GpuDriverOffer? offer;
        try
        {
            offer = await source.FindOfferAsync(gpu.Id, channel, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (UpdateChecker.IsFailure(ex, ct))
        {
            return Failed(gpu, channel, gpu.Vendor == GpuVendor.Nvidia ? "NVIDIA" : "AMD", ex);
        }

        return offer is null
            ? new GpuCheck(gpu, channel, null, null, null, null)
            : Evaluate(gpu, channel, offer, history, amdRelease);
    }
}
