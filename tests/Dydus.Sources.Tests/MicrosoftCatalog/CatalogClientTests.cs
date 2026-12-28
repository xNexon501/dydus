using System.Net;
using System.Text.RegularExpressions;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class CatalogClientTests
{
    /// <summary>No waits between tries, so tests stay fast.</summary>
    private static CatalogClient FastClient(
        HttpMessageHandler handler, ResponseCache? cache = null, CatalogPace? pace = null, Func<TimeSpan, CancellationToken, Task>? waitWhileBlocked = null) =>
        new(() => handler, cache, TimeSpan.Zero, pace, waitWhileBlocked: waitWhileBlocked);

    private static Task<IReadOnlyList<CatalogSearchRow>> Search(CatalogClient client, string query) =>
        client.GetAsync($"Search.aspx?q={query}", CatalogParser.ParseSearch, TestContext.Current.CancellationToken);

    private static Task<string> Get(CatalogClient client, string query = "x") =>
        client.GetAsync($"Search.aspx?q={query}", html => html, TestContext.Current.CancellationToken);

    private static async Task WithCacheAsync(Func<ResponseCache, Task> test)
    {
        string dir = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"));
        try
        {
            await test(new ResponseCache(dir, TimeSpan.FromHours(1)));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task BusyServer_IsAskedAgainOnAnotherConnection(HttpStatusCode busy)
    {
        int calls = 0;
        var handler = new FakeHandler(_ => ++calls <= 2
            ? new HttpResponseMessage(busy) { Content = new StringContent(Fixtures.SearchBusy) }
            : FakeHandler.Html(Fixtures.SearchAx210));
        using var client = FastClient(handler);

        Assert.NotEmpty(await Search(client, "x"));
        Assert.Equal(3, calls);
        Assert.True(client.Answered);
    }

    [Fact]
    public Task AlwaysBusyRequest_FailsAloneAndIsNotCached() => WithCacheAsync(async cache =>
    {
        var handler = new FakeHandler(uri => FakeHandler.Html(uri.Query == "?q=x" ? Fixtures.SearchBusy : Fixtures.SearchAx210));
        using var client = FastClient(handler, cache);

        await Assert.ThrowsAsync<SourceBusyException>(() => Search(client, "x"));

        Assert.Equal(CatalogClient.MaxTries, handler.Requests.Count);
        Assert.False(cache.TryGet(new Uri(CatalogClient.BaseUri, "Search.aspx?q=x").AbsoluteUri, out _));
        Assert.NotEmpty(await Search(client, "y"));
    });

    [Fact]
    public Task EveryAnswerBusy_StopsSendingButStillServesTheCache() => WithCacheAsync(async cache =>
    {
        bool busy = false;
        var pace = new CatalogPace();
        var handler = new FakeHandler(_ => FakeHandler.Html(busy ? Fixtures.SearchBusy : Fixtures.SearchAx210));
        using var client = FastClient(handler, cache, pace);
        await Search(client, "known");
        busy = true;

        for (int i = 0; i < 10; i++)
        {
            await Assert.ThrowsAsync<SourceBusyException>(() => Search(client, $"{i}"));
        }

        Assert.Equal(1 + CatalogClient.BlockAfterBusyAnswers, handler.Requests.Count);
        Assert.Equal(CatalogPace.BlockDuration.TotalMinutes, pace.BlockedFor.TotalMinutes, 0.1);

        // A new check during the block still knows what an earlier one was told.
        Assert.NotEmpty(await Search(client, "known"));
    });

    [Fact]
    public async Task Blocked_WithAWaiter_WaitsAndSendsThen()
    {
        var now = new DateTime(2026, 12, 22, 6, 0, 0, DateTimeKind.Utc);
        var pace = new CatalogPace(utcNow: () => now);
        pace.Block();
        var waits = new List<TimeSpan>();
        var handler = new FakeHandler(_ => FakeHandler.Html("ok"));
        using var client = FastClient(handler, pace: pace, waitWhileBlocked: (wait, _) =>
        {
            waits.Add(wait);
            now += wait;
            return Task.CompletedTask;
        });

        Assert.Equal("ok", await Get(client));
        Assert.Equal([CatalogPace.BlockDuration], waits);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Blocked_WaitCanBeCancelled()
    {
        var pace = new CatalogPace();
        pace.Block();
        using var cancel = new CancellationTokenSource();
        var handler = new FakeHandler(_ => FakeHandler.Html("ok"));
        using var client = FastClient(handler, pace: pace, waitWhileBlocked: (_, token) =>
        {
            cancel.Cancel();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync("Search.aspx?q=x", html => html, cancel.Token));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task BusyInTwoRounds_IsSkippedWithoutSending()
    {
        var now = new DateTime(2026, 12, 22, 6, 0, 0, DateTimeKind.Utc);
        var pace = new CatalogPace(utcNow: () => now);
        var handler = new FakeHandler(_ => FakeHandler.Html(Fixtures.SearchBusy));
        using var client = FastClient(handler, pace: pace);

        await Assert.ThrowsAsync<SourceBusyException>(() => Search(client, "x"));
        now += CatalogPace.BlockDuration;
        await Assert.ThrowsAsync<SourceBusyException>(() => Search(client, "x"));

        await Assert.ThrowsAsync<CatalogRequestSkippedException>(() => Search(client, "x"));
        Assert.Equal(2 * CatalogClient.MaxTries, handler.Requests.Count);
    }

    [Fact]
    public Task CachedAnswer_IsNotAskedForAgain() => WithCacheAsync(async cache =>
    {
        var handler = new FakeHandler(_ => FakeHandler.Html("ok"));
        using var client = FastClient(handler, cache);

        await Get(client);
        await Get(client);

        Assert.Single(handler.Requests);
    });

    /// <summary>Hands out a connection for each handler asked for, and counts what is sent over it.</summary>
    private sealed class Connections(Func<string, HttpResponseMessage> answer)
    {
        private readonly Func<string, HttpResponseMessage> _answer = answer;

        /// <summary>The searches sent over each connection, in the order the connections were opened.</summary>
        public List<List<string>> Sent { get; } = [];

        public int Closed { get; private set; }

        public HttpMessageHandler Open()
        {
            var sent = new List<string>();
            Sent.Add(sent);
            return new One(this, sent);
        }

        private sealed class One(Connections all, List<string> sent) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string query = request.RequestUri!.Query["?q=".Length..];
                sent.Add(query);
                return Task.FromResult(all._answer(query));
            }

            protected override void Dispose(bool disposing)
            {
                all.Closed++;
                base.Dispose(disposing);
            }
        }
    }

    [Fact]
    public void EveryConnection_StaysOnTheCatalogsAddress()
    {
        using var handler = CatalogClient.NewHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.Equal(HttpBody.Compression, handler.AutomaticDecompression);
        Assert.Equal(CatalogClient.ConnectTimeout, handler.ConnectTimeout);
    }

    [Fact]
    public async Task Connection_TakesAFewRequestsAndIsReplaced()
    {
        var connections = new Connections(_ => FakeHandler.Html("ok"));
        using (var client = new CatalogClient(connections.Open, slowdown: TimeSpan.Zero))
        {
            for (int i = 0; i < (2 * CatalogClient.RequestsPerConnection) + 1; i++)
            {
                await Get(client, $"{i}");
            }

            Assert.Equal([CatalogClient.RequestsPerConnection, CatalogClient.RequestsPerConnection, 1], connections.Sent.Select(s => s.Count));
            Assert.Equal(2, connections.Closed);
        }

        Assert.Equal(3, connections.Closed);
    }

    [Theory]
    [InlineData("busy page")]
    [InlineData("busy status")]
    [InlineData("lost")]
    public async Task ConnectionThatBroughtNoPage_IsNotUsedAgain(string trouble)
    {
        int asked = 0;
        var connections = new Connections(query => query != "trouble" || ++asked > 1
            ? FakeHandler.Html("ok")
            : trouble switch
            {
                "busy page" => FakeHandler.Html(Fixtures.SearchBusy),
                "busy status" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                _ => throw new HttpRequestException("reset"),
            });
        using var client = new CatalogClient(connections.Open, slowdown: TimeSpan.Zero);

        await Get(client, "first");
        Assert.Equal("ok", await Get(client, "trouble"));
        await Get(client, "last");

        Assert.Equal([["first", "trouble"], ["trouble", "last"]], connections.Sent);
    }

    [Fact]
    public async Task SecondTryAfterALostConnection_TakesANewOne_NotAnotherKeptOne()
    {
        // Two connections are kept; then the network changes, and both are dead.
        bool changed = false;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int opened = 0, waiting = 0;
        using var client = new CatalogClient(
            () =>
            {
                bool old = ++opened <= 2;
                return new AsyncHandler(async () =>
                {
                    if (!old)
                    {
                        return;
                    }

                    if (changed)
                    {
                        throw new HttpRequestException("reset");
                    }

                    if (++waiting == 2)
                    {
                        both.SetResult();
                    }

                    await both.Task;
                });
            },
            slowdown: TimeSpan.Zero);
        await Task.WhenAll(Get(client, "1"), Get(client, "2"));
        changed = true;

        Assert.Equal("ok", await Get(client, "3"));
        Assert.Equal(3, opened);
    }

    [Fact]
    public async Task RequestThatEndsAfterTheClientIsClosed_LeavesNoConnectionOpen()
    {
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int closed = 0;
        var client = new CatalogClient(() => new AsyncHandler(() => answer.Task, () => closed++), slowdown: TimeSpan.Zero);
        var request = Get(client);

        client.Dispose();
        Assert.Equal(0, closed);
        answer.SetResult();
        await Record.ExceptionAsync(() => request);

        Assert.Equal(1, closed);
    }

    [Fact]
    public async Task RequestsRunSideBySideUpToTheLimit()
    {
        int inFlight = 0, most = 0;
        var full = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = FastClient(new AsyncHandler(async () =>
        {
            int now = Interlocked.Increment(ref inFlight);
            lock (full)
            {
                most = Math.Max(most, now);
            }

            if (now == CatalogClient.MaxConcurrentRequests)
            {
                full.TrySetResult();
            }

            // All six have to be there at once; a seventh would show in the count.
            await full.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(20);
            Interlocked.Decrement(ref inFlight);
        }));

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Get(client, $"{i}")));

        Assert.Equal(CatalogClient.MaxConcurrentRequests, most);
    }

    private sealed class AsyncHandler(Func<Task> work, Action? closed = null) : HttpMessageHandler
    {
        protected override void Dispose(bool disposing)
        {
            closed?.Invoke();
            base.Dispose(disposing);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await work();
            return FakeHandler.Html("ok");
        }
    }

    [Fact]
    public async Task NoConnection_IsFoundOutOnce()
    {
        var handler = new FakeHandler(_ => throw new HttpRequestException(HttpRequestError.NameResolutionError));
        using var client = FastClient(handler);

        var first = await Assert.ThrowsAsync<SourceException>(() => Get(client, "x"));
        var second = await Assert.ThrowsAsync<SourceException>(() => Get(client, "y"));

        Assert.True(first.IsUnreachable);
        Assert.True(second.IsUnreachable);
        Assert.Equal(2, handler.Requests.Count);
        Assert.False(client.Answered);
    }

    [Fact]
    public async Task ConnectionLostBeforeTheFirstAnswer_IsForgottenOnceOneComes()
    {
        // "slow" is on its way while "lost" fails twice; its answer shows that there is a connection.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = FastClient(new SlowHandler(release.Task));
        var slow = Get(client, "slow");
        await Assert.ThrowsAsync<SourceException>(() => Get(client, "lost"));
        release.SetResult();

        Assert.Equal("ok", await slow);
        Assert.Equal("ok", await Get(client, "next"));
    }

    private sealed class SlowHandler(Task release) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.Query)
            {
                case "?q=lost":
                    throw new HttpRequestException(HttpRequestError.ConnectionError);
                case "?q=slow":
                    await release;
                    break;
            }

            return FakeHandler.Html("ok");
        }
    }

    [Fact]
    public async Task OneLostConnection_DoesNotStopTheOthers()
    {
        var handler = new FakeHandler(uri => uri.Query == "?q=lost" ? throw new HttpRequestException(HttpRequestError.ConnectionError) : FakeHandler.Html("ok"));
        using var client = FastClient(handler);
        await Get(client, "a");

        await Assert.ThrowsAsync<SourceException>(() => Get(client, "lost"));

        Assert.Equal("ok", await Get(client, "b"));
    }

    [Fact]
    public async Task NetworkError_IsTriedOnceMore()
    {
        int calls = 0;
        using var client = FastClient(new FakeHandler(_ => ++calls == 1 ? throw new HttpRequestException("reset") : FakeHandler.Html("ok")));

        Assert.Equal("ok", await Get(client));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ServerThatNeverAnswers_IsLeftForAnotherConnectionSoon()
    {
        using var handler = new StallingHandler();
        using var client = new CatalogClient(() => handler, slowdown: TimeSpan.Zero, firstTimeout: TimeSpan.FromMilliseconds(50));

        Assert.Equal("ok", await Get(client).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task ServerThatNeverAnswers_IsAskedOnlyByTheFirstRequest()
    {
        int calls = 0;
        using var handler = new SilentHandler(() => calls++);
        using var client = new CatalogClient(() => handler, slowdown: TimeSpan.Zero, firstTimeout: TimeSpan.FromMilliseconds(20), timeout: TimeSpan.FromMilliseconds(20));
        var ct = TestContext.Current.CancellationToken;

        var first = await Assert.ThrowsAsync<SourceException>(() => client.GetAsync("Search.aspx?q=1", s => s, ct));
        var second = await Assert.ThrowsAsync<SourceException>(() => client.GetAsync("Search.aspx?q=2", s => s, ct));

        Assert.Equal(2, calls);
        Assert.Equal(SourceProblem.NoAnswer, SourceProblems.Of(first));
        Assert.Equal(SourceProblem.NoAnswer, SourceProblems.Of(second));
    }

    private sealed class SilentHandler(Action called) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            called();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    /// <summary>The first request gets no answer at all.</summary>
    private sealed class StallingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (++Calls == 1)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return FakeHandler.Html("ok");
        }
    }

    [Fact]
    public async Task ConnectionResetInTheMiddleOfAPage_IsTriedOnceMoreThenASourceError()
    {
        int calls = 0;
        var handler = new FakeHandler(_ => ++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) }
            : FakeHandler.Html("ok"));
        using var client = FastClient(handler);
        Assert.Equal("ok", await Get(client));

        using var broken = FastClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) }));
        await Assert.ThrowsAsync<SourceException>(() => Get(broken));
    }

    /// <summary>What a body is after the server closed the connection halfway.</summary>
    internal sealed class BrokenStream : MemoryStream
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("reset");
    }

    private static HttpResponseMessage RedirectTo(Uri location) => new(HttpStatusCode.Found) { Headers = { Location = location } };

    [Fact]
    public async Task RedirectToTheErrorPage_IsSkippedFromThenOn()
    {
        var handler = new FakeHandler(_ => RedirectTo(new Uri("/Thanks.aspx?id=190", UriKind.Relative)));
        using var client = FastClient(handler);

        await Assert.ThrowsAsync<CatalogRequestSkippedException>(() => Get(client));
        await Assert.ThrowsAsync<CatalogRequestSkippedException>(() => Get(client));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RedirectElsewhere_IsAnError()
    {
        using var client = FastClient(new FakeHandler(_ => RedirectTo(new Uri("https://evil.example/Thanks.aspx"))));

        Assert.IsNotType<CatalogRequestSkippedException>(await Assert.ThrowsAsync<SourceException>(() => Get(client)));
    }

    [Theory]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task OtherStatus_IsAnError(HttpStatusCode status)
    {
        using var client = FastClient(new FakeHandler(_ => new HttpResponseMessage(status)));

        // Exactly SourceException: neither "busy" nor "skipped".
        await Assert.ThrowsAsync<SourceException>(() => Get(client));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedResponse_FailsWithoutRetry(bool lengthKnown)
    {
        byte[] page = new byte[CatalogClient.MaxResponseBytes + 1];
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = lengthKnown ? new ByteArrayContent(page) : new StreamContent(new UnseekableStream(page)),
        });
        using var client = FastClient(handler);

        await Assert.ThrowsAsync<SourceException>(() => Get(client));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ReadsAPageAtTheSizeLimit()
    {
        string page = new('x', CatalogClient.MaxResponseBytes);
        using var client = FastClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new UnseekableStream(System.Text.Encoding.UTF8.GetBytes(page))),
        }));

        Assert.Equal(page, await Get(client));
    }

    /// <summary>A body without a known length, like a chunked response.</summary>
    private sealed class UnseekableStream(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task ParserTimeout_IsASourceError()
    {
        using var client = FastClient(new FakeHandler(_ => FakeHandler.Html("ok")));

        var ex = await Assert.ThrowsAsync<SourceException>(() => client.GetAsync<string>(
            "Search.aspx?q=x", _ => throw new RegexMatchTimeoutException(), TestContext.Current.CancellationToken));
        Assert.IsType<RegexMatchTimeoutException>(ex.InnerException);
    }

    [Theory]
    [InlineData("https://evil.example/Search.aspx")]
    [InlineData("http://www.catalog.update.microsoft.com/Search.aspx")]
    public async Task RefusesUrlsOutsideTheAllowlist(string url)
    {
        var handler = new FakeHandler(_ => FakeHandler.Html("x"));
        using var client = FastClient(handler);

        await Assert.ThrowsAsync<SourceException>(() => client.GetAsync(url, html => html, TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }
}
