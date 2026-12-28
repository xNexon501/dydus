using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Dydus.Core;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// HTTP access to the Microsoft Update Catalog: HTTPS only, one allowlisted host, no redirects, bounded response size,
/// timeouts, a few requests side by side, and slower as soon as the catalog asks for it.
/// </summary>
internal sealed class CatalogClient : IDisposable
{
    public const string Host = "www.catalog.update.microsoft.com";

    /// <summary>
    /// WHY six: 51 searches took 8 s with six and 6 s with ten (measured 2026-12-22), so more would only be less polite.
    /// </summary>
    public const int MaxConcurrentRequests = 6;

    /// <summary>
    /// Requests sent over one connection before a new one takes its place. WHY not one: opening it takes 0.35 s, and the first
    /// answer on it 0.1 s longer, nearly half of the time of a search (measured 2026-12-27). WHY so few: the address stands for about
    /// ten servers that count requests on their own, and a connection always talks to the same one, which is busy after about 20
    /// (measured 2026-12-22). How new connections are shared out among the servers is not known. That a used-up server showed in every
    /// tenth answer (2026-12-22) looks as if they took turns, and then none gets more than 16 of the 138 searches of a first check. If it
    /// goes by chance, about 5 of them meet a busy server (both simulated), and each is asked again on another connection.
    /// </summary>
    internal const int RequestsPerConnection = 4;

    /// <summary>How often one request is sent before it counts as busy for now.</summary>
    internal const int MaxTries = 4;

    /// <summary>
    /// Busy answers in a row, to whatever request, after which no server is taken to answer any more. WHY more than the
    /// tries of two requests: the catalog's servers count on their own, and one that is used up shows in every tenth answer.
    /// </summary>
    internal const int BlockAfterBusyAnswers = 12;

    /// <summary>Busy answers in a row from which on requests start one after another instead of all at once.</summary>
    private const int SlowDownAfterBusyAnswers = 3;

    /// <summary>Search and details pages are 40-150 KB; anything much larger is not a catalog page.</summary>
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    public static readonly Uri BaseUri = new($"https://{Host}/");

    /// <summary>The wait before a request's third try; the fourth waits twice as long. The second goes out at once, on another connection.</summary>
    public static readonly TimeSpan DefaultSlowdown = TimeSpan.FromSeconds(2);

    /// <summary>For the connection alone. WHY shorter than an answer may take: a firewall that drops requests never says no.</summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// For the first try of a request; the second gets the whole <see cref="_timeout"/>. WHY so short: an answer takes about
    /// a second, but now and then a server never gives one, and the check waited a full minute for that single request
    /// (seen 2026-12-22). On another connection it is there at once.
    /// </summary>
    internal static readonly TimeSpan DefaultFirstTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan _defaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _minBlockWait = TimeSpan.FromSeconds(1);

    private readonly Func<HttpMessageHandler> _newHandler;
    private readonly Lock _idleLock = new();
    private readonly Stack<Connection> _idle = new();
    private readonly ResponseCache? _cache;
    private readonly SemaphoreSlim _gate = new(MaxConcurrentRequests);
    private readonly TimeSpan _slowdown;
    private readonly TimeSpan _timeout;
    private readonly TimeSpan _firstTimeout;
    private readonly CatalogPace _pace;
    private readonly Action<string>? _log;
    private readonly Func<TimeSpan, CancellationToken, Task>? _waitWhileBlocked;
    private readonly Lock _startLock = new();
    private DateTime _nextStartUtc = DateTime.MinValue;
    private bool _disposed;
    private int _busyInARow;
    private volatile bool _answered;
    private volatile SourceException? _unreachable;

    /// <param name="newHandler">For tests: called for every new connection.</param>
    public CatalogClient(
        Func<HttpMessageHandler>? newHandler = null,
        ResponseCache? cache = null,
        TimeSpan? slowdown = null,
        CatalogPace? pace = null,
        Action<string>? log = null,
        Func<TimeSpan, CancellationToken, Task>? waitWhileBlocked = null,
        TimeSpan? firstTimeout = null,
        TimeSpan? timeout = null)
    {
        _newHandler = newHandler ?? NewHandler;
        _cache = cache;
        _slowdown = slowdown ?? DefaultSlowdown;
        _firstTimeout = firstTimeout ?? DefaultFirstTimeout;
        _timeout = timeout ?? _defaultTimeout;
        _pace = pace ?? new CatalogPace();
        _log = log;
        _waitWhileBlocked = waitWhileBlocked;
    }

    /// <summary>
    /// WHY no redirects: a redirect could leave the allowlisted host; the catalog doesn't redirect normal pages, so any 3xx is
    /// treated as an error.
    /// </summary>
    internal static SocketsHttpHandler NewHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = HttpBody.Compression,
        ConnectTimeout = ConnectTimeout,
    };

    /// <summary>
    /// One connection to the catalog. WHY a handler of its own for each: a shared one doesn't say which connection a request goes
    /// out on, and neither the count of <see cref="RequestsPerConnection"/> nor "again on another one" could be kept.
    /// </summary>
    private sealed class Connection : IDisposable
    {
        public Connection(HttpMessageHandler handler)
        {
            Http = new HttpClient(handler, disposeHandler: true) { Timeout = _defaultTimeout };

            // A plain product token: no machine, user or contact details (no telemetry).
            Http.DefaultRequestHeaders.UserAgent.ParseAdd($"{ProductInfo.AsciiName}/{ProductInfo.Version}");
        }

        public HttpClient Http { get; }

        public int Requests { get; set; }

        public void Dispose() => Http.Dispose();
    }

    /// <summary>
    /// Fetches <paramref name="relativeUrl"/> (or takes it from the cache) and parses it. The response is
    /// cached only after <paramref name="parse"/> succeeded, so a broken or "busy" page is never served again.
    /// </summary>
    /// <exception cref="SourceBusyException">The catalog doesn't answer for now.</exception>
    public Task<T> GetAsync<T>(string relativeUrl, Func<string, T> parse, CancellationToken cancellationToken) =>
        SendAsync(relativeUrl, form: null, parse, cancellationToken);

    /// <summary>
    /// Posts a form to <paramref name="relativeUrl"/> and parses the answer. Never cached: the download dialog
    /// decides what gets installed, and the response cache lives in a folder a standard user can write to.
    /// </summary>
    /// <exception cref="SourceBusyException">The catalog doesn't answer for now.</exception>
    public Task<T> PostFormAsync<T>(
        string relativeUrl,
        IReadOnlyList<KeyValuePair<string, string>> form,
        Func<string, T> parse,
        CancellationToken cancellationToken) =>
        SendAsync(relativeUrl, form, parse, cancellationToken);

    /// <summary>A request got a real page back.</summary>
    public bool Answered => _answered;

    private async Task<T> SendAsync<T>(
        string relativeUrl,
        IReadOnlyList<KeyValuePair<string, string>>? form,
        Func<string, T> parse,
        CancellationToken cancellationToken)
    {
        var uri = new Uri(BaseUri, relativeUrl);
        if (uri.Scheme != Uri.UriSchemeHttps || !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase))
        {
            throw new SourceException($"Refusing a non-allowlisted URL: {uri}");
        }

        var cache = form is null ? _cache : null;
        string key = form is null
            ? uri.AbsoluteUri
            : $"{uri.AbsoluteUri} POST {string.Join('&', form.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"))}";
        if (cache is not null && cache.TryGet(key, out string cached))
        {
            try
            {
                return Read(parse, cached, uri);
            }
            catch (SourceException)
            {
                // A stale or damaged entry: fetch a fresh copy below.
            }
        }

        if (_pace.IsSkipped(key))
        {
            _log?.Invoke($"skipped for now (always busy, or no longer served): {uri}");
            throw new CatalogRequestSkippedException($"Microsoft Update Catalog request skipped for now (always busy, or no longer served): {uri}");
        }

        for (int attempt = 1; attempt <= MaxTries; attempt++)
        {
            if (attempt > 2 && _slowdown > TimeSpan.Zero)
            {
                await Task.Delay(_slowdown * (attempt - 2), cancellationToken).ConfigureAwait(false);
            }

            string? html = await FetchAsync(uri, form, cancellationToken).ConfigureAwait(false);
            if (html is null)
            {
                if (Interlocked.Increment(ref _busyInARow) >= BlockAfterBusyAnswers)
                {
                    Interlocked.Exchange(ref _busyInARow, 0);
                    _pace.Block();
                    _log?.Invoke($"every answer is a busy page, no more catalog requests for {CatalogPace.BlockDuration.TotalMinutes:0} min: {uri}");
                    throw new SourceBusyException("Microsoft Update Catalog asked to slow down (busy page).");
                }

                _log?.Invoke($"busy page ({attempt} of {MaxTries}): {uri}");
                continue;
            }

            Interlocked.Exchange(ref _busyInARow, 0);
            _answered = true;
            T result = Read(parse, html, uri);
            _pace.MarkAnswered(key);
            cache?.Set(key, html);
            return result;
        }

        if (_pace.MarkBusy(key))
        {
            _log?.Invoke($"only busy pages again for the same request, skipping it for {CatalogPace.SkipDuration.TotalHours:0} h: {uri}");
        }

        throw new SourceBusyException("Microsoft Update Catalog is busy for this request.");
    }

    /// <summary>One request, once it is allowed to go out. Null when the server answered that it is busy.</summary>
    private async Task<string?> FetchAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>>? form, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One retry: the catalog sometimes stalls on a single request (seen during research).
            for (int attempt = 1; ; attempt++)
            {
                await WaitForTurnAsync(uri, cancellationToken).ConfigureAwait(false);
                if (_unreachable is { } down && !_answered)
                {
                    // WHY not tried again: without a connection every further request fails the same way.
                    throw new SourceException(down.Message, down.InnerException!);
                }

                _log?.Invoke($"{(form is null ? "GET" : "POST")} {uri}");
                try
                {
                    return await AskAsync(uri, form, attempt == 1 ? _firstTimeout : _timeout, onNewConnection: attempt > 1, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < 2 && IsTransient(ex, cancellationToken))
                {
                    _log?.Invoke($"no answer, trying once more on another connection ({ex.GetType().Name}): {uri}");
                }
                catch (Exception ex) when (IsTransient(ex, cancellationToken))
                {
                    var failure = new SourceException($"Microsoft Update Catalog request failed: {uri} ({ex.Message})", ex);
                    if (!_answered)
                    {
                        // WHY also when it was only silent: a firewall or a dead server that swallows the requests would make each of a
                        // hundred searches wait for its own timeouts, minutes in all. One that has answered before is asked again.
                        _unreachable = failure;
                    }

                    throw failure;
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The page, or null when the server answered that it is busy (a busy page, HTTP 429 or 503).</summary>
    /// <param name="onNewConnection">WHY for a second try: what broke one kept connection (the PC slept, the network changed) broke all of them.</param>
    private async Task<string?> AskAsync(
        Uri uri, IReadOnlyList<KeyValuePair<string, string>>? form, TimeSpan timeout, bool onNewConnection, CancellationToken cancellationToken)
    {
        // WHY our own deadline: with ResponseHeadersRead, HttpClient.Timeout only covers the headers.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var connection = (onNewConnection ? null : TakeIdle()) ?? new Connection(_newHandler());
        bool good = false;
        try
        {
            connection.Requests++;
            using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, uri);
            if (form is not null)
            {
                request.Content = new FormUrlEncodedContent(form);
            }

            using var response = await connection.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                _log?.Invoke($"HTTP {(int)response.StatusCode}: {uri}");
                return null;
            }

            if (IsErrorPageRedirect(response, uri))
            {
                // WHY skip instead of fail: the search still lists some updates whose details page is gone
                // (seen 2026-11-29 for an old Intel chipset package). That says nothing about the device,
                // and asking again on every run would only ask for the same dead page.
                _pace.Skip(uri.AbsoluteUri);
                _log?.Invoke($"no longer served (redirect to the error page), skipping it for {CatalogPace.SkipDuration.TotalHours:0} h: {uri}");
                throw new CatalogRequestSkippedException($"Microsoft Update Catalog no longer serves {uri}.");
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new SourceException($"Microsoft Update Catalog answered {(int)response.StatusCode} for {uri}") { Status = response.StatusCode };
            }

            using var body = await HttpBody.ReadAsync(response.Content, MaxResponseBytes, $"Microsoft Update Catalog ({uri})", deadline.Token).ConfigureAwait(false);
            string html = CharsetOf(response.Content).GetString(body.GetBuffer(), 0, (int)body.Length);
            if (Read(CatalogParser.IsBusyPage, html, uri))
            {
                return null;
            }

            good = true;
            return html;
        }
        finally
        {
            // WHY only after a real page: after a busy one the same server would be busy again, and after an error the connection may be dead.
            if (!good || connection.Requests == RequestsPerConnection || !Keep(connection))
            {
                connection.Dispose();
            }
        }
    }

    private Connection? TakeIdle()
    {
        lock (_idleLock)
        {
            return _idle.TryPop(out var connection) ? connection : null;
        }
    }

    /// <summary>False once this client is disposed: a request that ends only then must not leave its connection open.</summary>
    private bool Keep(Connection connection)
    {
        lock (_idleLock)
        {
            if (!_disposed)
            {
                _idle.Push(connection);
            }

            return !_disposed;
        }
    }

    /// <summary>Waits out a block (or throws, when nobody waits for one), and spaces the starts while the catalog is busy.</summary>
    private async Task WaitForTurnAsync(Uri uri, CancellationToken cancellationToken)
    {
        while (_pace.BlockedFor is var blocked && blocked > TimeSpan.Zero)
        {
            if (_waitWhileBlocked is null)
            {
                throw new SourceBusyException("Microsoft Update Catalog asked to slow down; nothing is sent for now.");
            }

            // WHY at least a second: a wait of a few milliseconds right at the end of the block must not spin.
            var wait = blocked < _minBlockWait ? _minBlockWait : blocked;
            _log?.Invoke($"the catalog is busy, waiting {wait.TotalSeconds:0} s: {uri}");
            await _waitWhileBlocked(wait, cancellationToken).ConfigureAwait(false);
        }

        if (Volatile.Read(ref _busyInARow) < SlowDownAfterBusyAnswers || _slowdown <= TimeSpan.Zero)
        {
            return;
        }

        TimeSpan pause;
        lock (_startLock)
        {
            var now = DateTime.UtcNow;
            var start = now > _nextStartUtc ? now : _nextStartUtc;
            _nextStartUtc = start + (_slowdown / 4);
            pause = start - now;
        }

        if (pause > TimeSpan.Zero)
        {
            await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The catalog answers a request for an update it no longer serves with a redirect to its error page
    /// (<c>/Thanks.aspx?id=190</c>, seen 2026-11-29). The redirect itself is never followed.
    /// </summary>
    private static bool IsErrorPageRedirect(HttpResponseMessage response, Uri uri) =>
        (int)response.StatusCode is >= 300 and < 400
        && response.Headers.Location is { } location
        && new Uri(uri, location) is { } target
        && string.Equals(target.Host, Host, StringComparison.OrdinalIgnoreCase)
        && string.Equals(target.AbsolutePath, "/Thanks.aspx", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// WHY: the parser's regexes have match timeouts against hostile pages, and a timeout must end up as
    /// a source error for this one page, not as an exception that stops the whole check.
    /// </summary>
    private static T Read<T>(Func<string, T> parse, string html, Uri uri)
    {
        try
        {
            return parse(html);
        }
        catch (RegexMatchTimeoutException ex)
        {
            throw new SourceException($"Microsoft Update Catalog page could not be read in time: {uri}", ex);
        }
    }

    /// <summary>The catalog sends UTF-8; a charset .NET doesn't know falls back to it.</summary>
    private static Encoding CharsetOf(HttpContent content)
    {
        string? charset = content.Headers.ContentType?.CharSet?.Trim('"', ' ');
        if (string.IsNullOrEmpty(charset))
        {
            return Encoding.UTF8;
        }

        try
        {
            return Encoding.GetEncoding(charset);
        }
        catch (ArgumentException)
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>A network failure worth one more try, not the caller's own cancel.</summary>
    internal static bool IsTransient(Exception ex, CancellationToken cancellationToken) =>
        // IOException: the connection was reset while the body was being read. InvalidDataException: its compressed data broke off.
        ex is HttpRequestException or IOException or InvalidDataException
        || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    public void Dispose()
    {
        lock (_idleLock)
        {
            _disposed = true;
        }

        while (TakeIdle() is { } connection)
        {
            connection.Dispose();
        }

        _gate.Dispose();
    }
}

/// <summary>
/// The request is left out for now (see <see cref="CatalogPace.IsSkipped"/>): it got only busy pages in two rounds, or
/// the catalog redirected it to its error page. Nothing more is sent for it.
/// </summary>
internal sealed class CatalogRequestSkippedException : SourceException
{
    public CatalogRequestSkippedException()
    {
    }

    public CatalogRequestSkippedException(string message)
        : base(message)
    {
    }

    public CatalogRequestSkippedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
