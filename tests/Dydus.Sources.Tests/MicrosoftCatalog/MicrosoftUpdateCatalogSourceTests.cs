using System.Net;
using System.Text.RegularExpressions;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class MicrosoftUpdateCatalogSourceTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);

    /// <summary>No pacing, so tests stay fast.</summary>
    private static CatalogClient FastClient(FakeHandler handler, ResponseCache? cache = null, CatalogQuota? quota = null) =>
        new(handler, cache, TimeSpan.Zero, quota);

    [Fact]
    public async Task Client_BusyPage_NoRetryNothingCachedAndCatalogBlocked()
    {
        string dir = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ResponseCache(dir, TimeSpan.FromHours(1));
            var handler = new FakeHandler(_ => FakeHandler.Html(Fixtures.SearchBusy));
            using var client = FastClient(handler, cache);
            var ct = TestContext.Current.CancellationToken;

            await Assert.ThrowsAsync<SourceQuotaException>(() => client.GetAsync("Search.aspx?q=x", CatalogParser.ParseSearch, ct));
            Assert.Single(handler.Requests);
            Assert.False(cache.TryGet(new Uri(CatalogClient.BaseUri, "Search.aspx?q=x").AbsoluteUri, out _));

            // Busy answers count against the quota, so the next request is not even sent.
            await Assert.ThrowsAsync<SourceQuotaException>(() => client.GetAsync("Search.aspx?q=y", CatalogParser.ParseSearch, ct));
            Assert.Single(handler.Requests);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Client_StopsAtTheBudgetWithoutSending()
    {
        var handler = new FakeHandler(_ => FakeHandler.Html("ok"));
        using var client = FastClient(handler);
        var ct = TestContext.Current.CancellationToken;

        for (int i = 0; i < CatalogQuota.MaxRequests; i++)
        {
            await client.GetAsync($"Search.aspx?q={i}", html => html, ct);
        }

        await Assert.ThrowsAsync<SourceQuotaException>(() => client.GetAsync("Search.aspx?q=last", html => html, ct));
        Assert.Equal(CatalogQuota.MaxRequests, handler.Requests.Count);
    }

    [Fact]
    public async Task Client_WithWait_WaitsForTheBudgetInsteadOfFailing()
    {
        var now = new DateTime(2026, 12, 7, 6, 0, 0, DateTimeKind.Utc);
        var quota = new CatalogQuota(utcNow: () => now);
        var waits = new List<TimeSpan>();
        var handler = new FakeHandler(_ => FakeHandler.Html("ok"));

        // The wait moves the fake clock instead of sleeping.
        using var client = new CatalogClient(handler, null, TimeSpan.Zero, quota, waitForQuota: (wait, _) =>
        {
            waits.Add(wait);
            now += wait;
            return Task.CompletedTask;
        });
        var ct = TestContext.Current.CancellationToken;
        for (int i = 0; i < CatalogQuota.MaxRequests; i++)
        {
            await client.GetAsync($"Search.aspx?q={i}", html => html, ct);
        }

        Assert.Equal("ok", await client.GetAsync("Search.aspx?q=last", html => html, ct));

        Assert.Equal([CatalogQuota.Window], waits);
        Assert.Equal(CatalogQuota.MaxRequests + 1, handler.Requests.Count);
    }

    [Fact]
    public async Task Client_WithWait_CancelledWhileWaiting_SendsNothing()
    {
        var quota = new CatalogQuota();
        while (quota.TryTake())
        {
        }

        var handler = new FakeHandler(_ => FakeHandler.Html("ok"));
        using var cancel = new CancellationTokenSource();
        using var client = new CatalogClient(handler, null, TimeSpan.Zero, quota, waitForQuota: (wait, token) =>
        {
            cancel.Cancel();
            return Task.Delay(wait, token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("Search.aspx?q=x", html => html, cancel.Token));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Client_WithWait_BusyPageStillThrows()
    {
        var handler = new FakeHandler(_ => FakeHandler.Html(Fixtures.SearchBusy));
        int waited = 0;
        using var client = new CatalogClient(handler, null, TimeSpan.Zero, new CatalogQuota(), waitForQuota: (_, _) =>
        {
            waited++;
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<SourceQuotaException>(() => client.GetAsync("Search.aspx?q=x", CatalogParser.ParseSearch, TestContext.Current.CancellationToken));
        Assert.Single(handler.Requests);
        Assert.Equal(0, waited);
    }

    [Fact]
    public async Task Client_CacheHitsCostNoBudget()
    {
        string dir = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ResponseCache(dir, TimeSpan.FromHours(1));
            var handler = new FakeHandler(_ => FakeHandler.Html("ok"));
            var quota = new CatalogQuota();
            using var client = FastClient(handler, cache, quota);
            var ct = TestContext.Current.CancellationToken;

            await client.GetAsync("Search.aspx?q=x", html => html, ct);
            await client.GetAsync("Search.aspx?q=x", html => html, ct);

            Assert.Single(handler.Requests);
            Assert.Equal(CatalogQuota.MaxRequests - 1, quota.Remaining);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Client_PacesRequestStarts()
    {
        var handler = new FakeHandler(_ => FakeHandler.Html("ok"));
        using var client = new CatalogClient(handler, minInterval: TimeSpan.FromMilliseconds(100));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(i =>
            client.GetAsync($"Search.aspx?q={i}", html => html, TestContext.Current.CancellationToken)));

        // Four starts 100 ms apart: the last one can't begin before 300 ms.
        Assert.True(sw.ElapsedMilliseconds >= 290, $"took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Client_NeverHasMoreThanOneRequestInFlight()
    {
        int inFlight = 0, maxInFlight = 0;
        var handler = new FakeHandler(_ =>
        {
            int now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxInFlight, now);
            Thread.Sleep(50);
            Interlocked.Decrement(ref inFlight);
            return FakeHandler.Html("ok");
        });
        using var client = new CatalogClient(handler, minInterval: TimeSpan.Zero);

        // Task.Run: the fake handler blocks, so without it the callers would run one after another anyway.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() =>
            client.GetAsync($"Search.aspx?q={i}", html => html, TestContext.Current.CancellationToken))));

        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(1, maxInFlight);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }

    /// <summary>The catalog as recorded: the AX210 SUBSYS search, an empty search for anything else, one details page.</summary>
    private static FakeHandler RecordedCatalog() => new(uri =>
    {
        string url = Uri.UnescapeDataString(uri.PathAndQuery);
        if (url.StartsWith("/Search.aspx", StringComparison.Ordinal))
        {
            bool ax210 = url.Contains($"q={Fixtures.Ax210Subsys}&scol=", StringComparison.OrdinalIgnoreCase);
            return FakeHandler.Html(ax210 ? Fixtures.SearchAx210 : Fixtures.SearchNoResults);
        }

        return url.EndsWith(Fixtures.Ax210UpdateId, StringComparison.OrdinalIgnoreCase)
            ? FakeHandler.Html(Fixtures.DetailsAx210)
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    });

    [Fact]
    public void QueryIds_InstalledMatchFirstThenTheMostSpecificId()
    {
        // Installed driver matched on ...&SUBSYS_00208086 (index 1): that ID first, then the one with REV.
        var ids = MicrosoftUpdateCatalogSource.QueryIds(Fixtures.DevPcAx210());

        Assert.Equal([Fixtures.Ax210Subsys, Fixtures.DevPcAx210().HardwareIds[0]], ids);
    }

    [Fact]
    public void QueryIds_InstalledMatchOnACompatibleId_IsSearched()
    {
        // Intel ME Interface: the INF lists PCI\VEN_8086&DEV_43E0, which Windows reports as a compatible ID.
        const string meiDev = "PCI\\VEN_8086&DEV_43E0";
        var mei = Fixtures.DevPcDevices().First(d => d.Driver?.MatchingDeviceId == meiDev);

        var ids = MicrosoftUpdateCatalogSource.QueryIds(mei);

        Assert.Equal([meiDev, mei.HardwareIds[0]], ids);
    }

    [Fact]
    public void QueryIds_SkipsIdsWithBraces()
    {
        var device = Fixtures.DevPcAx210() with
        {
            Driver = null,
            HardwareIds = ["BTHENUM\\{0000111e-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&2024", "BTHENUM\\Plain"],
            CompatibleIds = [],
        };

        Assert.Equal(["BTHENUM\\Plain"], MicrosoftUpdateCatalogSource.QueryIds(device));
    }

    [Fact]
    public void QueryIds_DeviceWithoutDriver_CappedAndIncludesCompatibleIds()
    {
        var device = Fixtures.DevPcAx210() with { Driver = null };

        var ids = MicrosoftUpdateCatalogSource.QueryIds(device);

        Assert.Equal(MicrosoftUpdateCatalogSource.MaxQueriesPerDevice, ids.Count);
    }

    /// <summary>The dev PC's AX210 with an older driver than the catalog's newest, so its details page is read.</summary>
    private static Device OlderAx210()
    {
        var device = Fixtures.DevPcAx210();
        return device with { Driver = device.Driver! with { Version = "24.20.0.4" } };
    }

    [Fact]
    public async Task FindCandidates_UpToDateDevice_NeedsNoDetailsPage()
    {
        var handler = RecordedCatalog();
        using var source = new MicrosoftUpdateCatalogSource(FastClient(handler));
        var device = Fixtures.DevPcAx210();

        var candidates = await source.FindCandidatesAsync(device, _win11, TestContext.Current.CancellationToken);

        var candidate = Assert.Single(candidates);
        Assert.Equal(Fixtures.Ax210UpdateId, candidate.Id);
        Assert.Equal(new DriverVersion(24, 40, 0, 4), candidate.Version);
        Assert.Equal(26100, candidate.MinOsBuild);
        Assert.Equal(MicrosoftUpdateCatalogSource.SourceName, candidate.Source);
        Assert.Equal([Fixtures.Ax210Subsys], candidate.HardwareIds);
        var search = Assert.Single(handler.Requests);
        Assert.EndsWith("/Search.aspx", search.AbsolutePath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("https://www.catalog.update.microsoft.com", search.GetLeftPart(UriPartial.Authority));

        // The installed driver is exactly this version: the ranker reports the device as up to date, with no offer.
        var check = DriverRanker.Check(device, _win11, candidates);
        Assert.Equal(UpdateStatus.UpToDate, check.Status);
        Assert.Null(check.Best);
    }

    [Fact]
    public async Task FindCandidates_OlderDriver_ReadsOneDetailsPageAndOffersIt()
    {
        var handler = RecordedCatalog();
        using var source = new MicrosoftUpdateCatalogSource(FastClient(handler));
        var device = OlderAx210();

        var candidates = await source.FindCandidatesAsync(device, _win11, TestContext.Current.CancellationToken);

        var candidate = Assert.Single(candidates);
        Assert.Equal(new DriverVersion(24, 40, 0, 4), candidate.Version);
        Assert.Contains(Fixtures.Ax210Subsys, candidate.HardwareIds, StringComparer.OrdinalIgnoreCase);
        Assert.True(candidate.HardwareIds.Count > 1, "the hardware IDs come from the details page");
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(UpdateStatus.UpdateAvailable, DriverRanker.Check(device, _win11, candidates).Status);
    }

    [Fact]
    public void NotNewerFromSearch_NeverForADeviceWithoutADriverOrANewerRow()
    {
        var rows = CatalogParser.ParseSearch(Fixtures.SearchAx210)
            .Select(r => (Row: r, MinBuild: CatalogProducts.MinBuild(r.Products)))
            .ToList();

        Assert.Null(MicrosoftUpdateCatalogSource.NotNewerFromSearch(rows, Fixtures.Ax210Subsys, Fixtures.DevPcAx210() with { Driver = null }, _win11));
        Assert.Null(MicrosoftUpdateCatalogSource.NotNewerFromSearch(rows, Fixtures.Ax210Subsys, OlderAx210(), _win11));
        Assert.Null(MicrosoftUpdateCatalogSource.NotNewerFromSearch(rows, Fixtures.Ax210Subsys, Fixtures.DevPcAx210(), new TargetPlatform("amd64", 10, 0, 10240)));
        Assert.NotNull(MicrosoftUpdateCatalogSource.NotNewerFromSearch(rows, Fixtures.Ax210Subsys, Fixtures.DevPcAx210(), _win11));
    }

    [Fact]
    public async Task FindCandidates_StopsSearchingAtTheFirstIdWithResults()
    {
        var handler = RecordedCatalog();
        using var source = new MicrosoftUpdateCatalogSource(FastClient(handler));
        var device = Fixtures.DevPcAx210() with { Driver = null, HardwareIds = [Fixtures.Ax210Subsys, "PCI\\VEN_8086&DEV_2725"] };

        await source.FindCandidatesAsync(device, _win11, TestContext.Current.CancellationToken);

        // One search that found rows, one details page: the second ID is never searched.
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Client_SameRequestBusyTwiceInARow_IsSkippedWithoutSending()
    {
        var now = new DateTime(2026, 11, 29, 6, 0, 0, DateTimeKind.Utc);
        var quota = new CatalogQuota(utcNow: () => now);
        var handler = new FakeHandler(_ => FakeHandler.Html(Fixtures.SearchBusy));
        using var client = FastClient(handler, quota: quota);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<SourceQuotaException>(() => client.GetAsync("Search.aspx?q=x", CatalogParser.ParseSearch, ct));
        now += CatalogQuota.Window;
        await Assert.ThrowsAsync<SourceQuotaException>(() => client.GetAsync("Search.aspx?q=x", CatalogParser.ParseSearch, ct));
        now += CatalogQuota.Window;

        await Assert.ThrowsAsync<CatalogRequestSkippedException>(() => client.GetAsync("Search.aspx?q=x", CatalogParser.ParseSearch, ct));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(CatalogQuota.MaxRequests, quota.Remaining);
    }

    [Fact]
    public async Task FindCandidates_SkippedSearch_MovesOnToTheNextId()
    {
        var now = new DateTime(2026, 11, 29, 6, 0, 0, DateTimeKind.Utc);
        var quota = new CatalogQuota(utcNow: () => now);
        var device = Fixtures.DevPcAx210();
        string subsysUrl = new Uri(CatalogClient.BaseUri, MicrosoftUpdateCatalogSource.SearchUrl(Fixtures.Ax210Subsys)).AbsoluteUri;
        string revUrl = new Uri(CatalogClient.BaseUri, MicrosoftUpdateCatalogSource.SearchUrl(device.HardwareIds[0])).AbsoluteUri;
        quota.MarkBusy(subsysUrl);
        quota.MarkBusy(subsysUrl);
        now += CatalogQuota.Window;

        var handler = RecordedCatalog();
        using var source = new MicrosoftUpdateCatalogSource(FastClient(handler, quota: quota));
        var candidates = await source.FindCandidatesAsync(device, _win11, TestContext.Current.CancellationToken);

        // The recorded catalog has nothing for the REV ID, so nothing is found, but no error either.
        Assert.Empty(candidates);
        Assert.Equal(revUrl, Assert.Single(handler.Requests).AbsoluteUri);
    }

    private static HttpResponseMessage ErrorPageRedirect() => new(HttpStatusCode.Found)
    {
        Headers = { Location = new Uri("/Thanks.aspx?id=190", UriKind.Relative) },
    };

    [Fact]
    public async Task Client_RedirectToTheErrorPage_IsSkippedFromThenOn()
    {
        var handler = new FakeHandler(_ => ErrorPageRedirect());
        using var client = FastClient(handler);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<CatalogRequestSkippedException>(() => client.GetAsync("ScopedViewInline.aspx?updateid=x", html => html, ct));
        await Assert.ThrowsAsync<CatalogRequestSkippedException>(() => client.GetAsync("ScopedViewInline.aspx?updateid=x", html => html, ct));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Client_RedirectElsewhere_IsAnError()
    {
        using var client = FastClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://evil.example/Thanks.aspx") },
        }));

        var ex = await Assert.ThrowsAsync<SourceException>(() =>
            client.GetAsync("Search.aspx?q=x", html => html, TestContext.Current.CancellationToken));
        Assert.IsNotType<CatalogRequestSkippedException>(ex);
    }

    [Fact]
    public async Task FindCandidates_DetailsNoLongerServed_LeavesTheRowOut()
    {
        var handler = new FakeHandler(uri =>
            uri.AbsolutePath.EndsWith("Search.aspx", StringComparison.OrdinalIgnoreCase) ? FakeHandler.Html(Fixtures.SearchAx210) : ErrorPageRedirect());
        using var source = new MicrosoftUpdateCatalogSource(FastClient(handler));

        var candidates = await source.FindCandidatesAsync(OlderAx210(), _win11, TestContext.Current.CancellationToken);

        Assert.Empty(candidates);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("n/a", "Realtek - Net - 1168.10.720.2022", "1168.10.720.2022")]
    [InlineData("n/a", "AMD - UCM - 1.0.0.33", "1.0.0.33")]
    [InlineData("", "Intel System Driver Update (2603.9.4.0)", "2603.9.4.0")]
    [InlineData("24.40.0.4", "Intel net Driver Update (99.0.0.0)", "24.40.0.4")]
    public void VersionOf_FieldFirstThenTitle(string field, string title, string expected) =>
        Assert.Equal(DriverVersion.ParseOrNull(expected), MicrosoftUpdateCatalogSource.VersionOf(field, title));

    [Fact]
    public void SelectForDetails_ReadsTheVersionFromTheTitleWhenTheFieldIsNa()
    {
        var device = Fixtures.DevPcAx210();
        var naRow = new CatalogSearchRow(Guid.NewGuid(), "Intel - net - 24.90.0.1", "Windows 11 Client, version 24H2 and later, Servicing Drivers", "Drivers", new DateOnly(2026, 9, 16), "n/a", null);
        var oldRow = new CatalogSearchRow(Guid.NewGuid(), "Intel net Driver Update (24.40.0.4)", naRow.Products, "Drivers", new DateOnly(2026, 4, 12), "24.40.0.4", null);

        var selected = MicrosoftUpdateCatalogSource.SelectForDetails([(oldRow, 26100), (naRow, 26100)], device, _win11);

        Assert.Equal(naRow, Assert.Single(selected).Row);
    }

    [Fact]
    public async Task FindCandidates_DetailsWithoutVersionField_UseTheTitle()
    {
        string details = Fixtures.DetailsAx210.Replace(
            "ScopedViewHandler_version\">24.40.0.4<", "ScopedViewHandler_version\">n/a<", StringComparison.Ordinal);
        Assert.NotEqual(Fixtures.DetailsAx210, details);
        var handler = new FakeHandler(uri => FakeHandler.Html(
            uri.AbsolutePath.EndsWith("Search.aspx", StringComparison.OrdinalIgnoreCase) ? Fixtures.SearchAx210 : details));
        using var source = new MicrosoftUpdateCatalogSource(FastClient(handler));

        var candidates = await source.FindCandidatesAsync(OlderAx210(), _win11, TestContext.Current.CancellationToken);

        Assert.Equal(new DriverVersion(24, 40, 0, 4), Assert.Single(candidates).Version);
    }

    [Fact]
    public void BudgetOrder_ProblemsFirstThenPriorityOemClassesNeverInbox()
    {
        var devPc = Fixtures.DevPcDevices();
        var withProblem = devPc.First(d => d.Driver is { InfPath: { } p } && !p.StartsWith("oem", StringComparison.OrdinalIgnoreCase)) with { ProblemCode = 10 };

        var order = MicrosoftUpdateCatalogSource.BudgetOrder([.. devPc, withProblem]);

        static bool NeedsDriver(Device d) => d.Driver is null || d.ProblemCode is > 0;
        int problems = order.TakeWhile(NeedsDriver).Count();
        Assert.Contains(withProblem, order.Take(problems));
        var rest = order.Skip(problems).ToList();
        Assert.DoesNotContain(rest, NeedsDriver);
        Assert.NotEmpty(rest);
        Assert.All(rest, d => Assert.StartsWith("oem", d.Driver!.InfPath!, StringComparison.OrdinalIgnoreCase));
        string[] priority = ["Net", "Display", "MEDIA", "Bluetooth"];
        int lastPriority = rest.FindLastIndex(d => priority.Contains(d.ClassName, StringComparer.OrdinalIgnoreCase));
        int firstOther = rest.FindIndex(d => !priority.Contains(d.ClassName, StringComparer.OrdinalIgnoreCase));
        Assert.True(lastPriority < firstOther, "priority classes come before other OEM drivers");
    }

    [Fact]
    public void BudgetOrder_LeavesOutDevicesWithNothingToSearchFor()
    {
        const string Service = @"BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a}";
        var headphones = new Device { InstanceId = @"BTHENUM\1", FriendlyName = "AAP Server", HardwareIds = [Service + "_VID&0001004c_PID&2024", Service] };
        var network = new Device { InstanceId = @"PCI\1", FriendlyName = "Network Controller", HardwareIds = [@"PCI\VEN_8086&DEV_2725"], ProblemCode = 28 };

        Assert.Equal([network], MicrosoftUpdateCatalogSource.BudgetOrder([headphones, network]));
    }

    [Fact]
    public async Task FindCandidates_SameQueryTwice_FetchedOnce()
    {
        var handler = RecordedCatalog();
        using var source = new MicrosoftUpdateCatalogSource(FastClient(handler));
        var device = Fixtures.DevPcAx210();

        await source.FindCandidatesAsync(device, _win11, TestContext.Current.CancellationToken);
        await source.FindCandidatesAsync(device, _win11, TestContext.Current.CancellationToken);

        Assert.Single(handler.Requests);
    }

    [Fact]
    public void SelectForDetails_PrefersNewerVersionsAndCapsRequests()
    {
        var rows = CatalogParser.ParseSearch(Fixtures.SearchAx210)
            .Select(r => (Row: r, MinBuild: CatalogProducts.MinBuild(r.Products)))
            .ToList();
        var device = Fixtures.DevPcAx210();
        var older = device with { Driver = device.Driver! with { Version = "24.20.0.4" } };

        var selected = MicrosoftUpdateCatalogSource.SelectForDetails(rows, older, _win11);

        Assert.InRange(selected.Count, 1, MicrosoftUpdateCatalogSource.MaxDetailsPerDevice);
        Assert.All(selected, s => Assert.True(DriverVersion.ParseOrNull(s.Row.Version) > new DriverVersion(24, 20, 0, 4)));
        Assert.Equal("24.40.0.4", selected[0].Row.Version);
    }

    [Fact]
    public void SelectForDetails_SkipsRowsForNewerOrUnknownWindows()
    {
        var rows = CatalogParser.ParseSearch(Fixtures.SearchAx210)
            .Select(r => (Row: r, MinBuild: CatalogProducts.MinBuild(r.Products)))
            .ToList();
        var windows10 = new TargetPlatform("amd64", 10, 0, 19045);

        var selected = MicrosoftUpdateCatalogSource.SelectForDetails(rows, Fixtures.DevPcAx210() with { Driver = null }, windows10);

        Assert.All(selected, s => Assert.True(s.MinBuild <= 19045));
    }

    [Fact]
    public async Task Cache_SecondRunNeedsNoNetwork()
    {
        string dir = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ResponseCache(dir, TimeSpan.FromHours(1));
            var first = RecordedCatalog();
            using (var source = new MicrosoftUpdateCatalogSource(FastClient(first, cache)))
            {
                await source.FindCandidatesAsync(OlderAx210(), _win11, TestContext.Current.CancellationToken);
            }

            var second = new FakeHandler(_ => throw new InvalidOperationException("network used"));
            using (var source = new MicrosoftUpdateCatalogSource(FastClient(second, cache)))
            {
                var candidates = await source.FindCandidatesAsync(OlderAx210(), _win11, TestContext.Current.CancellationToken);
                Assert.Single(candidates);
            }

            Assert.Equal(2, first.Requests.Count);
            Assert.Empty(second.Requests);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Client_NonOkStatus_Throws(HttpStatusCode status)
    {
        using var client = FastClient(new FakeHandler(_ => new HttpResponseMessage(status)));

        var ex = await Assert.ThrowsAsync<SourceException>(() =>
            client.GetAsync("Search.aspx?q=x", html => html, TestContext.Current.CancellationToken));
        Assert.IsNotType<SourceQuotaException>(ex);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Client_OversizedResponse_FailsWithoutRetry(bool lengthKnown)
    {
        byte[] page = new byte[CatalogClient.MaxResponseBytes + 1];
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = lengthKnown ? new ByteArrayContent(page) : new StreamContent(new UnseekableStream(page)),
        });
        using var client = FastClient(handler);

        var ex = await Assert.ThrowsAsync<SourceException>(() =>
            client.GetAsync("Search.aspx?q=x", html => html, TestContext.Current.CancellationToken));
        Assert.IsNotType<SourceQuotaException>(ex);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Client_ReadsAPageAtTheSizeLimit()
    {
        string page = new('x', CatalogClient.MaxResponseBytes);
        using var client = FastClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnseekableStream(System.Text.Encoding.UTF8.GetBytes(page))),
        }));

        Assert.Equal(page, await client.GetAsync("Search.aspx?q=x", html => html, TestContext.Current.CancellationToken));
    }

    /// <summary>A body without a known length, like a chunked response.</summary>
    private sealed class UnseekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task Client_ParserTimeout_IsASourceError()
    {
        using var client = FastClient(new FakeHandler(_ => FakeHandler.Html("ok")));

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.GetAsync<string>(
            "Search.aspx?q=x", _ => throw new RegexMatchTimeoutException(), TestContext.Current.CancellationToken));
        Assert.IsType<RegexMatchTimeoutException>(ex.InnerException);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task Client_SlowDownStatus_BlocksLikeABusyPage(HttpStatusCode status)
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(status));
        using var client = FastClient(handler);
        var ct = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<SourceQuotaException>(() => client.GetAsync("Search.aspx?q=x", html => html, ct));
        await Assert.ThrowsAsync<SourceQuotaException>(() => client.GetAsync("Search.aspx?q=y", html => html, ct));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("https://evil.example/Search.aspx")]
    [InlineData("http://www.catalog.update.microsoft.com/Search.aspx")]
    public async Task Client_RefusesUrlsOutsideTheAllowlist(string url)
    {
        var handler = new FakeHandler(_ => FakeHandler.Html("x"));
        using var client = FastClient(handler);

        await Assert.ThrowsAsync<SourceException>(() => client.GetAsync(url, html => html, TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Client_RetriesOnceOnNetworkError()
    {
        int calls = 0;
        using var client = FastClient(new FakeHandler(_ =>
            ++calls == 1 ? throw new HttpRequestException("reset") : FakeHandler.Html("ok")));

        Assert.Equal("ok", await client.GetAsync("Search.aspx?q=x", html => html, TestContext.Current.CancellationToken));
        Assert.Equal(2, calls);
    }
}
