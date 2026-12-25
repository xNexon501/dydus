using System.Net;
using System.Text;
using Dydus.Core;

namespace Dydus.Sources.Gpu;

/// <summary>
/// Small HTTP GET client for the vendors' lookup answers and catalogs (a few KB to a few MB): HTTPS only, every URL and every
/// redirect hop on the vendor's host allowlist, bounded size, timeouts, one retry, and a short in-memory cache.
/// </summary>
internal sealed class VendorHttpClient : IDisposable
{
    /// <summary>AMD's manifests name <c>www2.ati.com</c>, which answers with one redirect to <c>drivers.amd.com</c>.</summary>
    public const int MaxRedirects = 3;

    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    /// <summary>WHY shorter than the lookups: the size is only shown, a slow answer must not hold up the check.</summary>
    private static readonly TimeSpan _sizeTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;
    private readonly string _vendor;
    private readonly IReadOnlySet<string> _hosts;
    private readonly int _maxResponseBytes;
    private readonly TimeSpan _cacheTtl;
    private readonly Action<string>? _log;
    // WHY in memory and not on disk like the catalog pages: these answers pick the installer that gets run elevated
    // (URL and version). A file cache would sit in a folder any process of the user can write to, so a non-admin
    // process could make the app download an older, still validly signed installer.
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, (DateTime StoredUtc, HttpStatusCode Status, byte[] Body)> _cache = new(StringComparer.Ordinal);

    public VendorHttpClient(
        string vendor,
        IReadOnlySet<string> hosts,
        int maxResponseBytes,
        HttpMessageHandler? handler = null,
        TimeSpan? cacheTtl = null,
        Action<string>? log = null)
    {
        // WHY redirects by hand: an automatic redirect could leave the allowlist; every hop is checked here instead.
        handler ??= new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = _timeout };

        // A plain product token: no machine, user or contact details (no telemetry).
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"{ProductInfo.AsciiName}/{ProductInfo.Version}");
        _vendor = vendor;
        _hosts = hosts;
        _maxResponseBytes = maxResponseBytes;
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
        _log = log;
    }

    /// <summary>
    /// Fetches <paramref name="uri"/> (or takes it from the cache) and parses the body as UTF-8 text. An answer is
    /// cached only after <paramref name="parse"/> succeeded. With <paramref name="parseNotFound"/> a 404 body is parsed
    /// too: NVIDIA answers an unknown GPU with 404 and a JSON body that says so.
    /// </summary>
    /// <exception cref="SourceException">Network error, a URL off the allowlist, an unexpected status, or a body too large.</exception>
    public Task<T> GetAsync<T>(Uri uri, Func<string, T> parse, CancellationToken cancellationToken, bool parseNotFound = false)
    {
        ArgumentNullException.ThrowIfNull(parse);

        // Both GPU vendors send JSON, which is UTF-8 (RFC 8259); a UTF-8 BOM is dropped so the JSON parser accepts it.
        return GetBytesAsync(uri, (_, body) => parse(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetString(body).TrimStart('﻿')), cancellationToken, parseNotFound);
    }

    /// <summary>
    /// Like <see cref="GetAsync{T}"/>, but hands <paramref name="parse"/> the status and the body's bytes as received
    /// (e.g. to check a published hash). A 404 reaches <paramref name="parse"/> only with <paramref name="parseNotFound"/>.
    /// </summary>
    /// <exception cref="SourceException">Network error, a URL off the allowlist, an unexpected status, or a body too large.</exception>
    public async Task<T> GetBytesAsync<T>(Uri uri, Func<HttpStatusCode, byte[], T> parse, CancellationToken cancellationToken, bool parseNotFound = false)
    {
        ArgumentNullException.ThrowIfNull(uri);
        ArgumentNullException.ThrowIfNull(parse);
        CheckAllowed(uri);

        string key = uri.AbsoluteUri;
        if (TryGetCached(key, out var status, out byte[] cached) && (status == HttpStatusCode.OK || parseNotFound))
        {
            return parse(status, cached);
        }

        (status, byte[] body) = await FetchAsync(uri, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound && !parseNotFound)
        {
            throw new SourceException($"{_vendor} answered 404 for {uri}") { Status = status };
        }

        T result = parse(status, body);
        lock (_cacheLock)
        {
            _cache[key] = (DateTime.UtcNow, status, body);
        }

        return result;
    }

    /// <summary>
    /// The size of a file in bytes from the response headers, without downloading it. Null when the server doesn't say
    /// or doesn't answer: the size is only shown to the user, so nothing may fail over it.
    /// </summary>
    /// <exception cref="SourceException">A URL off the allowlist.</exception>
    public async Task<long?> TryGetSizeAsync(Uri uri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(uri);
        CheckAllowed(uri);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_sizeTimeout);
        try
        {
            _log?.Invoke($"HEAD {uri}");
            using var request = new HttpRequestMessage(HttpMethod.Head, uri);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength is > 0 and var size ? size : null;
        }
        catch (Exception ex) when (IsTransient(ex, cancellationToken))
        {
            _log?.Invoke($"{_vendor} did not say the file size: {ex.Message}");
            return null;
        }
    }

    private bool TryGetCached(string key, out HttpStatusCode status, out byte[] body)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var entry) && DateTime.UtcNow - entry.StoredUtc <= _cacheTtl)
            {
                (status, body) = (entry.Status, entry.Body);
                return true;
            }
        }

        (status, body) = (default, []);
        return false;
    }

    private async Task<(HttpStatusCode Status, byte[] Body)> FetchAsync(Uri uri, CancellationToken cancellationToken)
    {
        // One retry: a single stalled request shouldn't turn into "check failed" for the GPU.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await FetchOnceAsync(uri, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < 2 && IsTransient(ex, cancellationToken))
            {
                // retry
            }
            catch (Exception ex) when (IsTransient(ex, cancellationToken))
            {
                throw new SourceException($"{_vendor} request failed: {uri} ({ex.Message})", ex);
            }
        }
    }

    private async Task<(HttpStatusCode Status, byte[] Body)> FetchOnceAsync(Uri uri, CancellationToken cancellationToken)
    {
        // WHY our own deadline: with ResponseHeadersRead, HttpClient.Timeout only covers the headers. One deadline
        // covers all redirect hops together.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);

        var current = uri;
        for (int hop = 0; ; hop++)
        {
            _log?.Invoke($"GET {current}");
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            int code = (int)response.StatusCode;
            if (code is >= 300 and < 400)
            {
                if (hop >= MaxRedirects || response.Headers.Location is not { } location)
                {
                    throw new SourceException($"{_vendor} answered {code} without a usable redirect for {current}") { Status = response.StatusCode };
                }

                var next = new Uri(current, location);
                CheckAllowed(next);
                current = next;
                continue;
            }

            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NotFound))
            {
                throw new SourceException($"{_vendor} answered {code} for {current}") { Status = response.StatusCode };
            }

            return (response.StatusCode, await ReadLimitedAsync(response.Content, current, deadline.Token).ConfigureAwait(false));
        }
    }

    private void CheckAllowed(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !_hosts.Contains(uri.Host))
        {
            throw new SourceException($"Refusing a URL that is not on the {_vendor} allowlist: {uri}");
        }
    }

    /// <summary>
    /// Reads the body up to the limit. WHY not HttpClient's buffer limit: it fails with an
    /// <see cref="HttpRequestException"/>, which looks like a network error and would be retried.
    /// </summary>
    private async Task<byte[]> ReadLimitedAsync(HttpContent content, Uri uri, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > _maxResponseBytes)
        {
            throw TooLarge(uri);
        }

        using var body = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[16384];
        int read;
        while ((read = await body.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > _maxResponseBytes)
            {
                throw TooLarge(uri);
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private SourceException TooLarge(Uri uri) =>
        new($"{_vendor} answered with more than {_maxResponseBytes} bytes: {uri}");

    private static bool IsTransient(Exception ex, CancellationToken cancellationToken) =>
        // IOException: the connection was reset while the body was being read. InvalidDataException: its compressed data broke off.
        ex is HttpRequestException or IOException or InvalidDataException
        || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

    public void Dispose() => _http.Dispose();
}
