using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources;
using Dydus.Sources.Chipset;
using Dydus.Sources.Download;
using Dydus.Sources.Gpu;
using Dydus.Sources.Intel;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Sources.Oem;
using Dydus.Sources.Realtek;
using Dydus.Windows.Trust;

namespace Dydus.Engine.Tests;

/// <summary>
/// Asks every driver source live about a few well-known devices and PCs, with the app's own classes: what breaks in the app breaks
/// here. Expected is only what stays true for years (there is an offer, its version can be read, it is not old), never an exact
/// version. Nothing is installed; the only driver downloaded is a small one of about 0.5 MB. Not part of a normal test run, see
/// <see cref="SourceWatchTests.EverySource_AnswersAsExpected"/>. Left out: Windows Update, which only knows the PC it runs on.
/// </summary>
internal static class SourceWatch
{
    /// <param name="Asked">What it is asked about, for the report.</param>
    /// <param name="AskAsync">Gives a short text about the answer. Any exception means that the app could not use the source.</param>
    internal sealed record Probe(string Source, string Asked, Func<Action<string>, CancellationToken, Task<string>> AskAsync);

    /// <param name="Text">What it has, or the error.</param>
    internal sealed record Answer(string Source, string Asked, Verdict Verdict, string Text, TimeSpan Time);

    internal enum Verdict
    {
        Good,

        /// <summary>No answer, or a refusal. That can be about the machine that asks: some servers turn data centers away.</summary>
        NoAnswer,

        /// <summary>It answered, but not with what the app expects.</summary>
        Changed,
    }

    /// <summary>For one source. Only there so that a server that never ends its answer can't hold up the others.</summary>
    private static readonly TimeSpan _limit = TimeSpan.FromMinutes(5);

    /// <summary>The Windows the sources are asked for. To be raised when makers stop listing drivers for it.</summary>
    private static readonly TargetPlatform _windows = new("amd64", 10, 0, 26200) { Release = "25H2" };

    private static readonly Device _wifi = Pci("Intel Wi-Fi 6E AX210", "8086", "2725", "00248086", "1A", "0280", "4d36e972-e325-11ce-bfc1-08002be10318");
    private static readonly Device _lan = Pci("Realtek PCIe GbE", "10EC", "8168", "E0001458", "16", "0200", "4d36e972-e325-11ce-bfc1-08002be10318");
    private static readonly Device _arc = Pci("Intel Arc A770", "8086", "56A0", "10208086", "08", "0300", "4d36e968-e325-11ce-bfc1-08002be10318");
    private static readonly Device _bluetooth = new()
    {
        InstanceId = @"USB\VID_8087&PID_0032\5&1",
        Description = "Intel Bluetooth of the AX210",
        ClassGuid = new Guid("e0cbf06c-cd8b-4647-bb8a-263b43f0f974"),
        HardwareIds = [@"USB\VID_8087&PID_0032&REV_0000", @"USB\VID_8087&PID_0032"],
    };

    /// <summary>The PCs are those of the recorded answers in tests/fixtures, so a new answer can be compared with an old one.</summary>
    internal static readonly IReadOnlyList<Probe> All =
    [
        new(MicrosoftUpdateCatalogSource.SourceName, "Intel AX210, Realtek PCIe GbE, with one download", CatalogAsync),
        new($"{MicrosoftUpdateCatalogSource.SourceName}, web pages only", "Intel AX210", CatalogPagesAsync),
        new("NVIDIA", "GeForce RTX 4070, Game Ready and Studio", NvidiaAsync),
        new("AMD graphics", "Radeon RX 7900 XTX and RX 5700 XT", AmdAsync),
        new(AmdChipsetPage.SourceName, "X870E", AmdChipsetAsync),
        new(IntelDriverList.SourceName, "AX210 Wi-Fi and Bluetooth, Arc A770", IntelAsync),
        new(RealtekLanPage.SourceName, "both PCIe packages", RealtekAsync),
        new(DellCatalog.SourceName, "XPS 13 9340", (log, ct) => OemAsync(Pc("Dell Inc.", sku: "0C87"), log, ct)),
        new(HpCatalog.SourceName, "board 880d", (log, ct) => OemAsync(Pc("HP", board: "880D"), log, ct)),
        new(LenovoCatalog.SourceName, "machine type 20XW", LenovoAsync),
        new(AsusCatalog.SourceName, "UX3405MA", (log, ct) => OemAsync(Pc("ASUSTeK COMPUTER INC.", board: "UX3405MA"), log, ct)),
        new(AcerCatalog.SourceName, "TravelMate P614-55", AcerAsync),
    ];

    /// <summary>Asks all of them side by side, and those with a problem once more after <paramref name="pause"/>.</summary>
    /// <param name="refusing">See <see cref="NeedsALook"/>.</param>
    public static async Task<IReadOnlyList<Answer>> AskAsync(
        IReadOnlyList<Probe> probes, IReadOnlySet<string> refusing, TimeSpan pause, Action<string> log, CancellationToken ct)
    {
        var answers = await Task.WhenAll(probes.Select(p => AskOneAsync(p, log, ct)));
        if (answers.Any(a => NeedsALook(a, refusing)))
        {
            log($"Asking again in {pause.TotalMinutes:0} minutes: {string.Join(", ", answers.Where(a => NeedsALook(a, refusing)).Select(a => a.Source))}");
            await Task.Delay(pause, ct);
            answers = await Task.WhenAll(probes.Zip(answers, (p, a) => NeedsALook(a, refusing) ? AskOneAsync(p, log, ct) : Task.FromResult(a)));
        }

        return answers;
    }

    /// <param name="refusing">
    /// Sources known to turn away the machine that asks. That one gives no answer is then no news; an answer that can't be read still is.
    /// </param>
    public static bool NeedsALook(Answer answer, IReadOnlySet<string> refusing) =>
        answer.Verdict == Verdict.Changed || (answer.Verdict == Verdict.NoAnswer && !refusing.Contains(answer.Source));

    private static async Task<Answer> AskOneAsync(Probe probe, Action<string> log, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_limit);
        var clock = Stopwatch.StartNew();
        try
        {
            string text = await probe.AskAsync(log, limit.Token);
            return new Answer(probe.Source, probe.Asked, Verdict.Good, text, clock.Elapsed);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log($"{probe.Source}: {ex}");
            return new Answer(probe.Source, probe.Asked, VerdictOf(ex), ErrorDetails.Of(ex), clock.Elapsed);
        }
    }

    internal static Verdict VerdictOf(Exception error) => SourceProblems.Of(error) switch
    {
        SourceProblem.NoAnswer or SourceProblem.NotSecure or SourceProblem.Busy or SourceProblem.TurnedOff => Verdict.NoAnswer,

        // WHY not every HTTP error: a 404 is a page that moved, a 400 a question that is no longer understood.
        SourceProblem.ServerError => StatusOf(error) is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests or HttpStatusCode.UnavailableForLegalReasons or >= HttpStatusCode.InternalServerError
            ? Verdict.NoAnswer
            : Verdict.Changed,
        _ => Verdict.Changed,
    };

    private static HttpStatusCode? StatusOf(Exception? error) => error switch
    {
        null => null,
        SourceException { Status: { } status } => status,
        PackageDownloadException { Status: { } status } => status,
        HttpRequestException { StatusCode: { } status } => status,
        _ => StatusOf(error.InnerException),
    };

    // The report

    /// <summary>
    /// The report as Markdown. WHY the first line has names only: the workflow compares it with the one before, and tells about it
    /// when another source is concerned, not every week.
    /// </summary>
    public static string Report(IReadOnlyList<Answer> answers, IReadOnlySet<string> refusing)
    {
        var look = answers.Where(a => NeedsALook(a, refusing)).ToList();
        var text = new StringBuilder();
        text.Append(look.Count == 0 ? "All driver sources answer as expected." : $"Need a look: {string.Join("; ", look.Select(a => a.Source))}").Append('\n');
        Section(look.Where(a => a.Verdict == Verdict.Changed), "Answered, but not as the app expects. Most likely the maker changed its page or list:");
        Section(look.Where(a => a.Verdict == Verdict.NoAnswer), "No answer, or a refusal. It may be only this machine that is turned away:");
        text.Append("\n| Source | Asked about | Answer | Seconds |\n| --- | --- | --- | --- |\n");
        foreach (var a in answers)
        {
            string result = a.Verdict switch
            {
                Verdict.Good => Code(a.Text),
                Verdict.Changed => "**not as expected**",
                _ when NeedsALook(a, refusing) => "**no answer**",
                _ => "no answer, as known",
            };
            text.Append(CultureInfo.InvariantCulture, $"| {a.Source} | {a.Asked} | {result} | {a.Time.TotalSeconds:0.0} |\n");
        }

        return text.ToString();

        void Section(IEnumerable<Answer> part, string title)
        {
            if (part.Any())
            {
                text.Append('\n').Append(title).Append("\n\n");
                foreach (var a in part)
                {
                    text.Append(CultureInfo.InvariantCulture, $"- **{a.Source}** ({a.Asked}): {Code(a.Text)}\n");
                }
            }
        }
    }

    /// <summary>Text from outside as Markdown code on one line. WHY: so it can't mention anybody, link anywhere or break the table.</summary>
    private static string Code(string text)
    {
        const int Max = 400;
        string line = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c is '`' ? '\'' : c is '|' ? '/' : c)).Trim();
        return $"`{(line.Length > Max ? line[..Max] + "..." : line)}`";
    }

    // The sources

    private static async Task<string> CatalogAsync(Action<string> log, CancellationToken ct)
    {
        using var catalog = new MicrosoftUpdateCatalogSource(log: log);
        var found = await catalog.FindAsync([_wifi, _lan], _windows, leaveOut: null, searched: null, ct);
        if (found.Values.Select(l => l.Error).FirstOrDefault(e => e is not null) is { } error)
        {
            throw error;
        }

        var wifi = BestOf(_wifi, found[_wifi].Candidates);
        var lan = BestOf(_lan, found[_lan].Candidates);
        RequireRecent(wifi.Candidate.Date, 24, "driver for the AX210");
        RequireRecent(lan.Candidate.Date, 24, "driver for the Realtek adapter");

        // WHY asked by itself: when this service fails, the app reads the catalog's web pages instead and only its log says so.
        var id = Guid.Parse(lan.Candidate.Id);
        using var service = new SyncServiceClient(log: log);
        var (updates, serviceError) = await service.GetAsync([id], ct);
        if (serviceError is not null)
        {
            throw serviceError;
        }

        Require(updates.Count == 1, "Microsoft's update service does not describe an update that the catalog lists.");

        // One package the whole way up to the install: hash, Microsoft's signature, the INF, and that it is for this adapter.
        var work = Directory.CreateTempSubdirectory("dydus-watch-");
        try
        {
            var download = await catalog.GetDownloadAsync(id, ct);
            using var downloader = new PackageDownloader(MicrosoftUpdateCatalogSource.DownloadHosts, maxBytes: 8 << 20);
            string cab = await downloader.DownloadAsync(download, work.FullName, ct);
            PackageVerifier.Verify(cab, work.CreateSubdirectory("package").FullName, _lan, lan, _windows, ExpectedSigner.MicrosoftWhql);
        }
        finally
        {
            work.Delete(recursive: true);
        }

        return $"{wifi.Candidate.Version} and {lan.Candidate.Version}, its package is signed and fits";
    }

    /// <summary>
    /// The way the app goes when Microsoft's update service is down. WHY watched too: it is hardly ever used, so nobody would notice
    /// that it no longer works.
    /// </summary>
    private static async Task<string> CatalogPagesAsync(Action<string> log, CancellationToken ct)
    {
        using var catalog = new MicrosoftUpdateCatalogSource(new CatalogClient(log: log), new SyncServiceClient(new ServiceDown(), log), log: log);
        var offer = BestOf(_wifi, await catalog.FindCandidatesAsync(_wifi, _windows, ct));
        await catalog.GetDownloadAsync(Guid.Parse(offer.Candidate.Id), ct);
        return $"{offer.Candidate.Version}, with a download address";
    }

    private static async Task<string> NvidiaAsync(Action<string> log, CancellationToken ct)
    {
        var card = new PciDeviceId(0x10DE, 0x2786, null, null, null);
        using var nvidia = new NvidiaSource(_windows.Build, laptop: false, log);
        var gameReady = OfferOf(await nvidia.FindOfferAsync(card, GpuChannel.GameReady, ct), 9, "Game Ready driver");
        var studio = OfferOf(await nvidia.FindOfferAsync(card, GpuChannel.Studio, ct), 12, "Studio driver");

        // The size comes from the download server, so this also says whether the file is there.
        Require(gameReady.SizeBytes is not null && studio.SizeBytes is not null, "NVIDIA's download server does not have the file that the lookup names.");
        return $"{gameReady.Version} and {studio.Version}";
    }

    private static async Task<string> AmdAsync(Action<string> log, CancellationToken ct)
    {
        // Two cards, because AMD keeps them in two lists: current ones, and older ones in "maintenance".
        using var amd = new AmdSource(log);
        var current = OfferOf(await amd.FindOfferAsync(new PciDeviceId(0x1002, 0x744C, null, null, 0xC8), GpuChannel.Recommended, ct), 9, "driver for the RX 7900 XTX");
        var older = OfferOf(await amd.FindOfferAsync(new PciDeviceId(0x1002, 0x731F, null, null, 0xC1), GpuChannel.Recommended, ct), 18, "driver for the RX 5700 XT");
        return $"{current.Version} and {older.Version}";
    }

    private static async Task<string> AmdChipsetAsync(Action<string> log, CancellationToken ct)
    {
        var release = await AmdChipsetPage.FetchAsync(windows11: true, log, ct);
        RequireRecent(release.Date, 18, "chipset package on this page");
        return $"{release.Revision}";
    }

    private static async Task<string> IntelAsync(Action<string> log, CancellationToken ct)
    {
        var packages = await IntelDriverList.FetchAsync(_windows, log, ct);
        RequireRecent(packages.Max(p => p.Released), 9, "driver in the list");
        var versions = new List<string>();
        foreach (var device in (Device[])[_wifi, _bluetooth, _arc])
        {
            var drivers = IntelDriverList.For(device, packages, _windows);
            Require(drivers.Count > 0, $"Intel's list has no driver for the {device.Description}.");
            versions.Add($"{drivers.Max(d => d.Version)}");
        }

        return string.Join(", ", versions);
    }

    private static async Task<string> RealtekAsync(Action<string> log, CancellationToken ct)
    {
        var releases = await RealtekLanPage.FetchAsync(handler: null, cache: null, log, ct);
        RequireRecent(releases.Max(r => r.Date), 18, "package on the page");
        return string.Join(" and ", releases.Select(r => r.PackageVersion));
    }

    /// <summary>Dell, HP and ASUS. The signature of Dell's and HP's lists is checked in there.</summary>
    private static async Task<string> OemAsync(SystemInfo pc, Action<string> log, CancellationToken ct)
    {
        string source = OemCatalogs.SourceFor(pc)!;
        var catalog = await OemCatalogs.LoadAsync(pc, _windows, [], log, ct);
        return DriversOf(source, catalog?.Candidates);
    }

    /// <summary>WHY not like the others: the app keeps Lenovo's descriptions on the disk, and here all of them have to be asked for.</summary>
    private static async Task<string> LenovoAsync(Action<string> log, CancellationToken ct)
    {
        var load = await LenovoSource.LoadAsync("20XW", _windows, biosVersion: null, [], descriptors: null, log, ct);
        string drivers = DriversOf(LenovoCatalog.SourceName, load?.Candidates);

        // WHY not all of them: Lenovo's list and files can be out of step for a short time while Lenovo renews them.
        Require(load!.SkippedDescriptors <= load.Descriptors / 4, $"{load.SkippedDescriptors} of {load.Descriptors} package descriptions of Lenovo can't be read.");
        return drivers;
    }

    private static async Task<string> AcerAsync(Action<string> log, CancellationToken ct)
    {
        var pack = await AcerSource.FindPackAsync("TravelMate P614-55", _windows, log, ct);
        Require(pack is not null, "Acer's list has no driver pack for this model any more.");
        return pack!.FileName;
    }

    // What is expected

    /// <summary>WHY no date here: the drivers of one PC model only get older, so any limit would be reached some day.</summary>
    private static string DriversOf(string source, IReadOnlyList<DriverCandidate>? drivers)
    {
        Require(drivers is { Count: > 0 }, $"{source} lists no drivers for this model any more.");
        Require(drivers!.All(d => d.HardwareIds.Count > 0 && d.Download is { } file && OemCatalogs.Hosts(source).Contains(file.Url.Host)), $"{source} lists drivers without hardware IDs or a file.");
        return $"{drivers!.Select(d => d.Id).Distinct().Count()} packages, the newest of {drivers!.Max(d => d.Date):yyyy-MM-dd}";
    }

    /// <summary>What the app would offer a PC on which the device has no driver.</summary>
    private static DriverOffer BestOf(Device device, IReadOnlyList<DriverCandidate> candidates) =>
        DriverRanker.Check(device, _windows, candidates).Best ?? throw new SourceException($"None of the {candidates.Count} drivers found is one for the {device.Description}.");

    private static GpuDriverOffer OfferOf(GpuDriverOffer? offer, int months, string what)
    {
        Require(offer is not null, $"There is no {what}.");
        RequireRecent(offer!.Date, months, what);
        return offer;
    }

    /// <summary>WHY: a list its maker has left behind still answers, and the app would say "up to date" for good.</summary>
    private static void RequireRecent(DateOnly date, int months, string what) =>
        Require(date >= DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(-months), $"The newest {what} is of {date:yyyy-MM-dd}, more than {months} months ago. Is this still the place where the maker publishes them?");

    /// <summary>A <see cref="SourceException"/>, because it means the same as an answer that can't be read.</summary>
    private static void Require(bool expected, string otherwise)
    {
        if (!expected)
        {
            throw new SourceException(otherwise);
        }
    }

    private static Device Pci(string name, string vendor, string device, string subsystem, string revision, string pciClass, string classGuid)
    {
        string chip = $@"PCI\VEN_{vendor}&DEV_{device}";
        return new Device
        {
            InstanceId = $@"{chip}&SUBSYS_{subsystem}&REV_{revision}\4&1",
            Description = name,
            ClassGuid = new Guid(classGuid),
            HardwareIds = [$"{chip}&SUBSYS_{subsystem}&REV_{revision}", $"{chip}&SUBSYS_{subsystem}", $"{chip}&CC_{pciClass}00", $"{chip}&CC_{pciClass}"],
            CompatibleIds = [$"{chip}&REV_{revision}", chip],
        };
    }

    private static SystemInfo Pc(string maker, string? sku = null, string? board = null) => new()
    {
        OsVersion = "10.0.26200",
        OsBuild = 26200,
        Architecture = "X64",
        SystemManufacturer = maker,
        SystemSku = sku,
        BaseBoardProduct = board,
    };

    /// <summary>Microsoft's update service on a bad day.</summary>
    private sealed class ServiceDown : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
