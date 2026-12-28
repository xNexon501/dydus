using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Sources;
using Dydus.Sources.Oem;
using Dydus.Sources.WindowsUpdate;

namespace Dydus.Engine.Tests;

/// <summary>
/// The results a window gets before Windows Update has answered. The rule all of it hangs on: the whole check ends with the same results
/// as without them, whoever answers first, last or not at all.
/// </summary>
public class EarlyResultsTests
{
    private const string Catalog = "Microsoft Update Catalog";
    private const string Maker = "Dell";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26100);
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Device Dev(string id, string? version = "1.0.0.0", uint? problem = null) => new()
    {
        InstanceId = id,
        FriendlyName = id,
        ClassName = "System",
        HardwareIds = [id],
        ProblemCode = problem,
        Driver = version is null ? null : new InstalledDriver { Version = version, Date = new DateOnly(2025, 1, 1), InfPath = "oem1.inf" },
    };

    private static DriverCandidate Offer(Device device, string source, ushort major) => new()
    {
        Source = source,
        Id = $"{source} {major}",
        Title = device.InstanceId,
        Version = new DriverVersion(major, 0, 0, 0),
        Date = new DateOnly(2026, 1, 1),
        Architectures = ["amd64"],
        MinOsBuild = 26100,
        HardwareIds = [device.InstanceId],
    };

    // What Windows Update has for each: newer than the shown offer, older, the only one, one that only it can install, for a storage
    // controller, hidden there, and nothing.
    private static readonly Device _newer = Dev("NEWER");
    private static readonly Device _older = Dev("OLDER");
    private static readonly Device _only = Dev("ONLY");
    private static readonly Device _missing = Dev("MISSING", version: null, problem: 28);
    private static readonly Device _storage = Dev("STORAGE") with { ClassName = "SCSIAdapter", ClassGuid = DriverRanker.BootCriticalClasses.First() };
    private static readonly Device _hidden = Dev("HIDDEN");
    private static readonly Device _current = Dev("CURRENT", "9.0.0.0");
    private static readonly Device _failed = Dev("FAILED");
    private static readonly Device _busy = Dev("BUSY");
    private static readonly Device _nothing = Dev("NOTHING");
    private static readonly Device _lan = Dev("LAN");

    private static readonly IReadOnlyList<Device> _devices = [_newer, _older, _only, _missing, _storage, _hidden, _current, _failed, _busy, _nothing, _lan];

    private enum Source
    {
        WindowsUpdate,
        Maker,
        Chipset,
        Catalog,
        Realtek,
        Intel,
    }

    /// <summary>A check whose sources answer when the test says so.</summary>
    private sealed class FakeCheck : IDisposable
    {
        private readonly TaskCompletionSource<UpdateChecker.WindowsUpdateAnswer> _windowsUpdate = new();
        private readonly TaskCompletionSource<(UpdateChecker.Findings, AcerPack?)> _maker = new();
        private readonly TaskCompletionSource<UpdateChecker.Findings> _chipset = new();
        private readonly TaskCompletionSource<UpdateChecker.CatalogFindings> _catalog = new();
        private readonly TaskCompletionSource<(IReadOnlyList<RealtekLanNote>, UpdateChecker.Findings)> _realtek = new();
        private readonly TaskCompletionSource<UpdateChecker.Findings> _intel = new();
        private readonly TaskCompletionSource<CheckRun> _early = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _stop = new();

        public FakeCheck(bool early, IReadOnlyList<Device>? devices = null, bool hasMaker = true)
        {
            // As the real sources: a check that is stopped ends them.
            _stop.Token.Register(() =>
            {
                _windowsUpdate.TrySetCanceled(_stop.Token);
                _catalog.TrySetCanceled(_stop.Token);
            });
            Whole = UpdateChecker.CollectAsync(
                new UpdateChecker.Asked(_windowsUpdate.Task, _maker.Task, _chipset.Task, _catalog.Task, _realtek.Task, _intel.Task),
                devices ?? _devices,
                _win11,
                known: null,
                (id, version) => Task.FromResult(id == _missing.InstanceId ? null : Offer((devices ?? _devices).First(d => d.InstanceId == id), Catalog, version.Major)),
                hasMaker,
                () => HasInternet,
                early ? TakeEarly : null,
                log: null,
                _stop);
        }

        private void TakeEarly(CheckRun run)
        {
            EarlyCalls++;
            _early.SetResult(run);
        }

        public Task<CheckRun> Whole { get; }

        public Task<CheckRun> Early => _early.Task;

        public int EarlyCalls { get; private set; }

        public bool HasInternet { get; set; } = true;

        /// <summary>What the catalog says about the connection, and the devices it could not be asked about.</summary>
        public (UpdateChecker.CatalogReach Reach, SourceException? Error) CatalogState { get; init; } = (UpdateChecker.CatalogReach.Asked, null);

        public void Cancel() => _stop.Cancel();

        public void Answer(Source source)
        {
            switch (source)
            {
                case Source.WindowsUpdate:
                    var windowsUpdate = new UpdateChecker.Findings();
                    windowsUpdate.Of(_newer).Add(Offer(_newer, DriverCandidate.WindowsUpdateSourceName, 3));
                    windowsUpdate.Of(_older).Add(Offer(_older, DriverCandidate.WindowsUpdateSourceName, 2));
                    foreach (var device in (Device[])[_only, _missing, _storage, _hidden, _current, _failed, _busy, _lan])
                    {
                        windowsUpdate.Of(device).Add(Offer(device, DriverCandidate.WindowsUpdateSourceName, 2));
                    }

                    windowsUpdate.Notes.Add("a note of Windows Update");
                    _windowsUpdate.SetResult(new UpdateChecker.WindowsUpdateAnswer(windowsUpdate, Failed: false));
                    break;
                case Source.Maker:
                    var maker = new UpdateChecker.Findings();
                    maker.Of(_newer).Add(Offer(_newer, Maker, 2));
                    maker.Notes.Add("a note of the maker");
                    _maker.SetResult((maker, null));
                    break;
                case Source.Chipset:
                    var chipset = new UpdateChecker.Findings();
                    chipset.Notes.Add("a note about the chipset");
                    _chipset.SetResult(chipset);
                    break;
                case Source.Catalog:
                    var catalog = new UpdateChecker.Findings();
                    catalog.Of(_older).Add(Offer(_older, Catalog, 3));
                    catalog.Of(_storage).Add(Offer(_storage, Catalog, 2));
                    catalog.Of(_current).Add(Offer(_current, Catalog, 1));
                    catalog.Notes.Add("a note of the catalog");
                    var errors = new Dictionary<Device, SourceException>
                    {
                        [_failed] = CatalogState.Error ?? new SourceException("answered 503") { Status = System.Net.HttpStatusCode.ServiceUnavailable },
                        [_busy] = new SourceBusyException("busy"),
                    };
                    catalog.Fail(Catalog, errors[_failed], log: null, devices: 1);
                    _catalog.SetResult(new UpdateChecker.CatalogFindings(catalog, errors, CatalogState.Reach));
                    break;
                case Source.Realtek:
                    _realtek.SetResult(([new RealtekLanNote(_lan, "1.0.0.0", new RealtekLanRelease(RealtekLanFamily.Ndis, "10.80.50", 80, new DateOnly(2026, 10, 5)))], new UpdateChecker.Findings()));
                    break;
                case Source.Intel:
                    _intel.SetResult(new UpdateChecker.Findings());
                    break;
            }
        }

        public void AnswerAllBut(params Source[] silent)
        {
            foreach (var source in Enum.GetValues<Source>().Except(silent))
            {
                Answer(source);
            }
        }

        /// <summary>Turned off, no answer in time, no connection: for the check all of them are a failure of the source.</summary>
        public void FailWindowsUpdate(string message = "Windows Update did not answer within 5 minutes.")
        {
            var found = new UpdateChecker.Findings();
            found.Fail(WindowsUpdateSource.SourceName, new SourceException(message, new TimeoutException()), log: null);
            _windowsUpdate.SetResult(new UpdateChecker.WindowsUpdateAnswer(found, Failed: true));
        }

        public void AnswerWindowsUpdate(UpdateChecker.WindowsUpdateAnswer answer) => _windowsUpdate.SetResult(answer);

        public void BreakMaker() => _maker.SetException(new InvalidOperationException("a bug"));

        public void Dispose() => _stop.Dispose();
    }

    /// <summary>All of a check that anybody shows, installs or logs, in its order.</summary>
    private static string Text(CheckRun run)
    {
        static string Of(DriverCandidate c) => $"{c.Source}/{c.Id}/{c.Version}";
        return string.Join('\n',
        [
            .. run.Results.Select(r => string.Join(" | ",
                r.Device.InstanceId, r.Status, r.CatalogPending, r.Error, r.Check?.ManualOnly,
                r.Check?.Best is { } best ? $"{Of(best.Candidate)} {best.MatchedId} {best.MatchIndex}" : "-",
                string.Join(", ", r.Check?.Rejected.Select(c => $"{Of(c.Candidate)} {c.Reason}") ?? []),
                string.Join(", ", r.Found?.Select(Of) ?? []))),
            .. run.Notes,
            .. run.Failures.Select(f => f.ToString()),
            .. run.RealtekLanNotes.Select(n => n.Device.InstanceId),
            .. run.WindowsUpdateDrivers.Select(d => $"{d.Key}: {string.Join(", ", d.Value)}"),
            $"{run.WuaFailed} {run.Offline} {run.InternetWorks} {run.AcerPack}",
        ]);
    }

    private static DeviceResult ResultOf(CheckRun run, Device device) => run.Results.Single(r => r.Device.InstanceId == device.InstanceId);

    private static async Task<CheckRun> WholeAsync(Action<FakeCheck> windowsUpdate)
    {
        using var check = new FakeCheck(early: false);
        windowsUpdate(check);
        check.AnswerAllBut(Source.WindowsUpdate);
        return await check.Whole.WaitAsync(_limit, Ct);
    }

    private static IEnumerable<Source[]> Orders(Source[] left) =>
        left.Length == 0 ? [[]] : left.SelectMany(first => Orders([.. left.Where(s => s != first)]).Select(rest => (Source[])[first, .. rest]));

    [Fact]
    public async Task WholeCheck_IsTheSame_InEveryOrderOfAnswers()
    {
        string expected = Text(await WholeAsync(c => c.Answer(Source.WindowsUpdate)));
        int early = 0;
        foreach (var order in Orders(Enum.GetValues<Source>()))
        {
            using var check = new FakeCheck(early: true);
            foreach (var source in order)
            {
                if (source == Source.WindowsUpdate && order[^1] == source)
                {
                    await check.Early.WaitAsync(_limit, Ct);
                }

                check.Answer(source);
            }

            Assert.Equal(expected, Text(await check.Whole.WaitAsync(_limit, Ct)));
            Assert.Equal(order[^1] == Source.WindowsUpdate ? 1 : 0, check.EarlyCalls);
            early += check.EarlyCalls;
        }

        Assert.Equal(120, early);
    }

    [Fact]
    public async Task Early_IsWhatTheCheckFindsWhenWindowsUpdateHasNothing()
    {
        using var check = new FakeCheck(early: true);
        check.AnswerAllBut(Source.WindowsUpdate);
        var early = await check.Early.WaitAsync(_limit, Ct);

        Assert.Equal(Text(await WholeAsync(c => c.AnswerWindowsUpdate(new(new UpdateChecker.Findings(), Failed: false)))), Text(early));
        Assert.False(check.Whole.IsCompleted);

        // Shown and ready to be installed, in the engine's words: what the user can tick now.
        Assert.Equal([_newer, _older, _storage], early.Results.Where(r => r.Status == DeviceStatus.UpdateAvailable).Select(r => r.Device));
        Assert.True(ResultOf(early, _storage).Check!.ManualOnly);
        Assert.Empty(early.WindowsUpdateDrivers);

        string before = Text(early);
        check.Answer(Source.WindowsUpdate);
        var whole = await check.Whole.WaitAsync(_limit, Ct);

        // The list that is on the screen is not changed behind the window's back.
        Assert.Equal(before, Text(early));
        Assert.Equal(new DriverVersion(3, 0, 0, 0), ResultOf(whole, _newer).Check!.Best!.Candidate.Version);
        Assert.Equal(ResultOf(early, _older).Check!.Best, ResultOf(whole, _older).Check!.Best);
        Assert.Equal(DeviceStatus.UpdateAvailable, ResultOf(whole, _only).Status);
        Assert.Equal(DeviceStatus.UpdateAvailable, ResultOf(whole, _missing).Status);
        Assert.Equal(DeviceStatus.UpToDate, ResultOf(whole, _current).Status);
        Assert.True(ResultOf(whole, _storage).Check!.ManualOnly);
    }

    [Theory]
    [InlineData("Windows Update did not answer within 5 minutes.")]
    [InlineData("Windows Update search failed (0x80070422): The service cannot be started.")]
    public async Task WindowsUpdateFails_AfterTheEarlyResults_EndsAsWithoutThem(string message)
    {
        string expected = Text(await WholeAsync(c => c.FailWindowsUpdate(message)));
        using var check = new FakeCheck(early: true);
        check.AnswerAllBut(Source.WindowsUpdate);
        var early = await check.Early.WaitAsync(_limit, Ct);
        Assert.DoesNotContain(early.Failures, f => f.Source == WindowsUpdateSource.SourceName);

        check.FailWindowsUpdate(message);
        var whole = await check.Whole.WaitAsync(_limit, Ct);

        Assert.Equal(expected, Text(whole));
        Assert.Equal(WindowsUpdateSource.SourceName, whole.Failures[0].Source);
        Assert.True(whole.WuaFailed);
        Assert.Equal(early.Results.Select(r => (r.Device, r.Status)), whole.Results.Select(r => (r.Device, r.Status)));
    }

    [Fact]
    public async Task HiddenInWindowsUpdate_ComesWithTheAnswer()
    {
        using var check = new FakeCheck(early: true);
        check.AnswerAllBut(Source.WindowsUpdate);
        Assert.Empty((await check.Early.WaitAsync(_limit, Ct)).WindowsUpdateDrivers);
        var drivers = new Dictionary<string, IReadOnlyList<WindowsUpdateDriver>> { [_hidden.InstanceId] = [new("id", "a driver", IsHidden: true)] };

        check.AnswerWindowsUpdate(new(new UpdateChecker.Findings(), Failed: false) { Drivers = drivers });

        Assert.Same(drivers, (await check.Whole.WaitAsync(_limit, Ct)).WindowsUpdateDrivers);
    }

    [Fact]
    public async Task Cancelled_AfterTheEarlyResults_EndsWithoutAnAnswer()
    {
        using var check = new FakeCheck(early: true);
        check.AnswerAllBut(Source.WindowsUpdate);
        await check.Early.WaitAsync(_limit, Ct);

        check.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.Whole.WaitAsync(_limit, Ct));
        Assert.Equal(1, check.EarlyCalls);
    }

    [Fact]
    public async Task Cancelled_BeforeTheOthersAnswered_GivesNoEarlyResults()
    {
        using var check = new FakeCheck(early: true);
        check.AnswerAllBut(Source.WindowsUpdate, Source.Catalog);

        check.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.Whole.WaitAsync(_limit, Ct));
        Assert.Equal(0, check.EarlyCalls);
    }

    [Fact]
    public async Task ABugInAnotherSource_StopsTheCheckAndIsTheReason()
    {
        using var check = new FakeCheck(early: true);
        check.AnswerAllBut(Source.WindowsUpdate, Source.Maker);

        check.BreakMaker();

        Assert.Equal("a bug", (await Assert.ThrowsAsync<InvalidOperationException>(() => check.Whole.WaitAsync(_limit, Ct))).Message);
        Assert.Equal(0, check.EarlyCalls);
    }

    /// <summary>Nothing over the internet has answered, so only Windows Update can tell whether the PC is offline: nothing is shown before it.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MaybeOffline_WaitsForWindowsUpdate(bool fromTheCache)
    {
        var state = (fromTheCache ? UpdateChecker.CatalogReach.NotAsked : UpdateChecker.CatalogReach.Unreachable, new SourceException("no connection", new HttpRequestException(HttpRequestError.NameResolutionError)));
        using var check = new FakeCheck(early: true, hasMaker: false) { CatalogState = state, HasInternet = !fromTheCache };
        check.AnswerAllBut(Source.WindowsUpdate);
        await Task.WhenAny(check.Early, Task.Delay(100, Ct));
        Assert.Equal(0, check.EarlyCalls);

        check.FailWindowsUpdate();

        var whole = await check.Whole.WaitAsync(_limit, Ct);
        Assert.True(whole.Offline);
        Assert.Equal(DeviceStatus.NotChecked, ResultOf(whole, _failed).Status);
        Assert.Equal(0, check.EarlyCalls);
    }

    /// <summary>All answers came from the cache, Windows said there is internet, and then the connection went: the list stays.</summary>
    [Fact]
    public async Task ConnectionLost_AfterTheEarlyResults_NamesTheFailureAndIsNotOffline()
    {
        using var check = new FakeCheck(early: true, hasMaker: false) { CatalogState = (UpdateChecker.CatalogReach.NotAsked, null) };
        check.AnswerAllBut(Source.WindowsUpdate);
        await check.Early.WaitAsync(_limit, Ct);

        check.HasInternet = false;
        check.FailWindowsUpdate("Windows Update search failed (0x8024402C): no connection");

        var whole = await check.Whole.WaitAsync(_limit, Ct);
        Assert.False(whole.Offline);
        Assert.Contains(whole.Failures, f => f.Source == WindowsUpdateSource.SourceName);
    }

    [Fact]
    public async Task AThousandDevices_EndTheSame()
    {
        List<Device> devices = [.. Enumerable.Range(0, 1000).Select(i => Dev($"DEVICE{i}", i % 10 == 0 ? null : "1.0.0.0", i % 10 == 0 ? 28u : null))];
        var texts = new List<string>();
        foreach (bool early in (bool[])[false, true])
        {
            using var check = new FakeCheck(early, [.. _devices, .. devices]);
            check.AnswerAllBut(Source.WindowsUpdate);
            if (early)
            {
                Assert.Equal(1011, (await check.Early.WaitAsync(_limit, Ct)).Results.Count);
            }

            var found = new UpdateChecker.Findings();
            devices.ForEach(d => found.Of(d).Add(Offer(d, DriverCandidate.WindowsUpdateSourceName, 2)));
            check.AnswerWindowsUpdate(new(found, Failed: false));
            var whole = await check.Whole.WaitAsync(_limit, Ct);
            Assert.Equal(1000 + 3, whole.Results.Count(r => r.Status == DeviceStatus.UpdateAvailable));
            texts.Add(Text(whole));
        }

        Assert.Equal(texts[0], texts[1]);
    }

    private static CheckRun Run(params (Device Device, DriverCandidate[] Found)[] devices) =>
        new([.. devices.Select(d => new DeviceResult(d.Device, DriverRanker.Check(d.Device, _win11, d.Found), null, NotChecked: false))], [], false, [], []);

    private static HistoryEntry Entry(Device device, string? kept, int offered, InstallResult result) => new(
        "1", DateTimeOffset.Now, device.InstanceId, device.InstanceId, device.InstanceId,
        new HistoryDriver(kept, new DateOnly(2025, 1, 1), "x", "oem1.inf"), new HistoryDriver($"{offered}.0.0.0", new DateOnly(2026, 1, 1), "x", "oem2.inf"),
        null, $"{Catalog} 1", result, null, null, OfferedVersion: $"{offered}.0.0.0");

    [Fact]
    public void Complete_NothingChangedSince_IsTheWholeCheck()
    {
        var early = Run((_newer, [Offer(_newer, Maker, 2)]));
        var whole = Run((_newer, [Offer(_newer, Maker, 2), Offer(_newer, Catalog, 3)]));

        Assert.Same(whole, UpdateChecker.Complete(early, early with { Notes = ["changed"] }, whole, _win11, history: null));
    }

    /// <summary>Installed from the early results, then Windows Update answers.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void Complete_AfterAnInstall_OffersOnlyWhatIsNewerThanIt(ushort fromWindowsUpdate, bool offered)
    {
        DriverCandidate installed = Offer(_newer, Maker, 2), other = Offer(_older, Maker, 2), added = Offer(_newer, Catalog, fromWindowsUpdate);
        var early = Run((_newer, [installed]), (_older, [other]), (_only, []));
        var whole = Run((_newer, [installed, added]), (_older, [other]), (_only, [Offer(_only, Catalog, 2)]));
        var entry = Entry(_newer, "1.0.0.0", 2, InstallResult.Installed);
        var shown = RunAftermath.Apply(early, [entry], now: null);

        var run = UpdateChecker.Complete(early, shown, whole, _win11, InstallHistory.Empty.Add(entry));

        Assert.Equal(offered ? added : null, ResultOf(run, _newer).Check!.Best?.Candidate);
        Assert.Equal("2.0.0.0", ResultOf(run, _newer).Device.Driver!.Version);
        Assert.Equal(other, ResultOf(run, _older).Check!.Best!.Candidate);
        Assert.Equal(DeviceStatus.UpdateAvailable, ResultOf(run, _only).Status);
    }

    /// <summary>What nobody has seen before the restart: a device with its first offer, and one with a newer driver than the installed one.</summary>
    [Fact]
    public void NewOffers_AreTheDevicesThatHadNoneBefore()
    {
        DriverCandidate installed = Offer(_newer, Maker, 2), other = Offer(_older, Maker, 2);
        var early = Run((_newer, [installed]), (_older, [other]), (_only, []));
        var whole = Run((_newer, [installed, Offer(_newer, Catalog, 3)]), (_older, [other, Offer(_older, Catalog, 3)]), (_only, [Offer(_only, Catalog, 2)]));
        var entry = Entry(_newer, "1.0.0.0", 2, InstallResult.Installed);
        var shown = RunAftermath.Apply(early, [entry], now: null);

        var run = UpdateChecker.Complete(early, shown, whole, _win11, InstallHistory.Empty.Add(entry));

        Assert.Equal(["ONLY"], UpdateChecker.NewOffers(early, whole));
        Assert.Equal(["NEWER", "ONLY"], UpdateChecker.NewOffers(shown, run).Order());
        Assert.Empty(UpdateChecker.NewOffers(whole, whole));
    }

    /// <summary>What Windows refused in the run, what the user undid, and a device that appeared in it.</summary>
    /// <param name="readAgain">The devices could be read after the run.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Complete_DoesNotBringBackWhatWasDecidedSince(bool readAgain)
    {
        var appeared = Dev("APPEARED");
        DriverCandidate first = Offer(_newer, Maker, 2), refused = Offer(_older, Catalog, 2), undone = Offer(_only, Maker, 2);
        var early = Run((_newer, [first]), (_older, []), (_only, [undone]));
        var whole = Run((_newer, [first]), (_older, [refused]), (_only, [undone, Offer(_only, Catalog, 3)]));
        HistoryEntry[] entries =
        [
            Entry(_newer, "1.0.0.0", 2, InstallResult.KeptCurrent),
            Entry(_older, "1.0.0.0", 2, InstallResult.KeptCurrent),
            Entry(_only, "2.0.0.0", 1, InstallResult.RolledBack),
        ];
        var shown = RunAftermath.Apply(early, entries, now: readAgain ? [_newer with { }, _older with { }, _only with { }] : null);
        shown = shown with { Results = [.. shown.Results, new DeviceResult(appeared, DriverRanker.Check(appeared, _win11, []), null, NotChecked: false)] };
        var history = entries.Aggregate(InstallHistory.Empty, (all, e) => all.Add(e));

        var run = UpdateChecker.Complete(early, shown, whole, _win11, history);

        Assert.Equal(["NEWER", "OLDER", "ONLY", "APPEARED"], run.Results.Select(r => r.Device.InstanceId));
        Assert.DoesNotContain(run.Results, r => r.Status == DeviceStatus.UpdateAvailable);
    }

    /// <summary>A failed install leaves its offer on the list; a newer one takes its place.</summary>
    [Fact]
    public void Complete_AfterAFailedInstall_KeepsTheOfferUntilThereIsANewerOne()
    {
        DriverCandidate a = Offer(_newer, Maker, 2), b = Offer(_older, Maker, 2), added = Offer(_older, Catalog, 3);
        var early = Run((_newer, [a]), (_older, [b]));
        var whole = Run((_newer, [a]), (_older, [b, added]));
        HistoryEntry[] entries = [Entry(_newer, "1.0.0.0", 2, InstallResult.Failed), Entry(_older, "1.0.0.0", 2, InstallResult.Failed)];
        var shown = RunAftermath.Apply(early, entries, now: [_newer with { }, _older with { }]);

        var run = UpdateChecker.Complete(early, shown, whole, _win11, entries.Aggregate(InstallHistory.Empty, (all, e) => all.Add(e)));

        Assert.Equal([a, added], run.Results.Select(r => r.Check!.Best!.Candidate));
    }
}
