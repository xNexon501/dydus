using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Dydus.Core;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// HTTP access to the Microsoft Update Catalog: HTTPS only, one allowlisted host, no redirects,
/// bounded response size, timeouts, and a polite request rate (the catalog rate-limits bursts).
/// </summary>
internal sealed class CatalogClient : IDisposable
{
    public const string Host = "www.catalog.update.microsoft.com";
    /// <summary>
    /// Strictly one request in flight. The catalog's limit is a request count over time (see
    /// <see cref="CatalogQuota"/>), so parallel requests would only spend the budget faster.
    /// </summary>
    public const int MaxConcurrentRequests = 1;

    /// <summary>Search and details pages are 40-150 KB; anything much larger is not a catalog page.</summary>
    public const int MaxResponseBytes = 4 * 1024 * 1024;

    public static readonly Uri BaseUri = new($"https://{Host}/");

    /// <summary>
    /// Minimum gap between request starts. Pacing alone doesn't avoid the quota (it counts requests per
    /// window, measured 2026-11-29), it only keeps a burst from looking like a flood.
    /// </summary>
    public static readonly TimeSpan DefaultMinInterval = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _minQuotaWait = TimeSpan.FromSeconds(1);

    private readonly HttpClient _http;
    private readonly ResponseCache? _cache;
    private readonly SemaphoreSlim _gate = new(MaxConcurrentRequests);
    private readonly TimeSpan _minInterval;
    private readonly CatalogQuota _quota;
    private readonly Action<string>? _log;
    private readonly Func<TimeSpan, CancellationToken, Task>? _waitForQuota;
    private readonly Lock _paceLock = new();
    private DateTime _nextStartUtc = DateTime.MinValue;

    public CatalogClient(
        HttpMessageHandler? handler = null,
        ResponseCache? cache = null,
        TimeSpan? minInterval = null,
        CatalogQuota? quota = null,
        Action<string>? log = null,
        Func<TimeSpan, CancellationToken, Task>? waitForQuota = null)
    {
        // WHY no redirects: a redirect could leave the allowlisted host; the catalog doesn't redirect
        // normal pages, so any 3xx is treated as an error.
        handler ??= new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = _timeout,
        };

        // A plain product token: no machine, user or contact details (no telemetry).
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"{ProductInfo.AsciiName}/{ProductInfo.Version}");
        _cache = cache;
        _minInterval = minInterval ?? DefaultMinInterval;
        _quota = quota ?? new CatalogQuota();
        _log = log;
        _waitForQuota = waitForQuota;
    }

    /// <summary>
    /// Fetches <paramref name="relativeUrl"/> (or takes it from the cache) and parses it. The response is
    /// cached only after <paramref name="parse"/> succeeded, so a broken or "busy" page is never served again.
    /// </summary>
    /// <exception cref="SourceQuotaException">The request budget is used up, or the catalog answered "busy".</exception>
    public Task<T> GetAsync<T>(string relativeUrl, Func<string, T> parse, CancellationToken cancellationToken) =>
        SendAsync(relativeUrl, form: null, parse, cancellationToken);

    /// <summary>
    /// Posts a form to <paramref name="relativeUrl"/> and parses the answer. Never cached: the download dialog
    /// decides what gets installed, and the response cache lives in a folder a standard user can write to.
    /// Counts against the same request budget as pages.
    /// </summary>
    /// <exception cref="SourceQuotaException">The request budget is used up, or the catalog answered "busy".</exception>
    public Task<T> PostFormAsync<T>(
        string relativeUrl,
        IReadOnlyList<KeyValuePair<string, string>> form,
        Func<string, T> parse,
        CancellationToken cancellationToken) =>
        SendAsync(relativeUrl, form, parse, cancellationToken);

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

        if (_quota.IsSkipped(key))
        {
            _log?.Invoke($"skipped for now (busy page twice in a row, or no longer served): {uri}");
            throw new CatalogRequestSkippedException($"Microsoft Update Catalog request skipped for now (busy page twice in a row, or no longer served): {uri}");
        }

        string html = await FetchAsync(uri, form, cancellationToken).ConfigureAwait(false);
        if (Read(CatalogParser.IsBusyPage, html, uri))
        {
            // WHY no retry: busy answers count against the quota, so retrying keeps the block alive.
            bool skipped = _quota.MarkBusy(key);
            _log?.Invoke(skipped
                ? $"busy page again for the same request, skipping it for {CatalogQuota.SkipDuration.TotalHours:0} h: {uri}"
                : $"busy page, no more catalog requests for {CatalogQuota.Window.TotalMinutes:0} min: {uri}");
            throw new SourceQuotaException("Microsoft Update Catalog asked to slow down (busy page).");
        }

        T result = Read(parse, html, uri);
        _quota.MarkAnswered(key);
        cache?.Set(key, html);
        return result;
    }

    private async Task<string> FetchAsync(Uri uri, IReadOnlyList<KeyValuePair<string, string>>? form, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // One retry: the catalog sometimes stalls on a single request (seen during research).
            for (int attempt = 1; ; attempt++)
            {
                await PaceAsync(cancellationToken).ConfigureAwait(false);
                while (!_quota.TryTake())
                {
                    if (_waitForQuota is null)
                    {
                        throw new SourceQuotaException("Microsoft Update Catalog request budget used up for now.");
                    }

                    // WHY at least a second: TryTake and UntilNext read the clock separately, so a zero wait right at
                    // the window's edge must not spin.
                    var wait = _quota.UntilNext;
                    if (wait < _minQuotaWait)
                    {
                        wait = _minQuotaWait;
                    }

                    _log?.Invoke($"request budget used up, waiting {wait.TotalSeconds:0} s: {uri}");
                    await _waitForQuota(wait, cancellationToken).ConfigureAwait(false);
                }

                _log?.Invoke($"{(form is null ? "GET" : "POST")} {uri}");
                try
                {
                    // WHY our own deadline: with ResponseHeadersRead, HttpClient.Timeout only covers the headers.
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(_timeout);
                    using var request = new HttpRequestMessage(form is null ? HttpMethod.Get : HttpMethod.Post, uri);
                    if (form is not null)
                    {
                        request.Content = new FormUrlEncodedContent(form);
                    }

                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                    if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                    {
                        // WHY like a busy page: both mean "back off", and as per-device errors they would
                        // spend the whole budget on rows that only say "check failed".
                        _quota.MarkBusy();
                        _log?.Invoke($"HTTP {(int)response.StatusCode}, no more catalog requests for {CatalogQuota.Window.TotalMinutes:0} min: {uri}");
                        throw new SourceQuotaException($"Microsoft Update Catalog asked to slow down (HTTP {(int)response.StatusCode}).");
                    }

                    if (IsErrorPageRedirect(response, uri))
                    {
                        // WHY skip instead of fail: the search still lists some updates whose details page is gone
                        // (seen 2026-11-29 for an old Intel chipset package). That says nothing about the device,
                        // and asking again on every run would spend budget on the same dead page.
                        _quota.Skip(uri.AbsoluteUri);
                        _log?.Invoke($"no longer served (redirect to the error page), skipping it for {CatalogQuota.SkipDuration.TotalHours:0} h: {uri}");
                        throw new CatalogRequestSkippedException($"Microsoft Update Catalog no longer serves {uri}.");
                    }

                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        throw new SourceException($"Microsoft Update Catalog answered {(int)response.StatusCode} for {uri}");
                    }

                    return await ReadLimitedAsync(response.Content, uri, deadline.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < 2 && IsTransient(ex, cancellationToken))
                {
                    // retry
                }
                catch (Exception ex) when (IsTransient(ex, cancellationToken))
                {
                    throw new SourceException($"Microsoft Update Catalog request failed: {uri} ({ex.Message})", ex);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Spaces request starts at least <see cref="_minInterval"/> apart, across all callers.</summary>
    private async Task PaceAsync(CancellationToken cancellationToken)
    {
        TimeSpan wait;
        lock (_paceLock)
        {
            var now = DateTime.UtcNow;
            var start = now > _nextStartUtc ? now : _nextStartUtc;
            _nextStartUtc = start + _minInterval;
            wait = start - now;
        }

        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Reads the body up to <see cref="MaxResponseBytes"/>. WHY not HttpClient's buffer limit: it fails with
    /// an <see cref="HttpRequestException"/>, which looks like a network error and would be retried, spending
    /// one more request of the budget on a page that will be just as large again.
    /// </summary>
    private static async Task<string> ReadLimitedAsync(HttpContent content, Uri uri, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaxResponseBytes)
        {
            throw TooLarge(uri);
        }

        using var body = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
            {
                throw TooLarge(uri);
            }

            buffer.Write(chunk, 0, read);
        }

        return CharsetOf(content).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static SourceException TooLarge(Uri uri) =>
        new($"Microsoft Update Catalog answered with more than {MaxResponseBytes} bytes, which is not a catalog page: {uri}");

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

    private static bool IsTransient(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or HttpIOException
        || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}

/// <summary>
/// The request is left out for now (see <see cref="CatalogQuota.IsSkipped"/>): it got the busy page on two tries in
/// a row, or the catalog redirected it to its error page. Nothing more is sent for it.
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
