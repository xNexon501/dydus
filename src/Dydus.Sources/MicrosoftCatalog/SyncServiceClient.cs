using System.Net;
using System.Text;
using System.Xml.Linq;
using Dydus.Core;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// Microsoft's update sync service (open specification MS-WSUSSS; WSUS servers read it): the full description of up to
/// a hundred catalog updates in one request, by the same update IDs. It replaces a details page and a download dialog
/// per driver. Anonymous: a server introduces itself with an ID of its own choice, and DYDUŚ makes a new random one
/// for every run, so nothing about this PC is sent.
/// </summary>
internal sealed class SyncServiceClient : IDisposable
{
    public const string Host = "sws.update.microsoft.com";

    /// <summary>The service takes up to 100. WHY fewer: an answer has about 13 KB per update, and half-size ones side by side are done sooner.</summary>
    internal const int UpdatesPerRequest = 50;

    internal const int MaxConcurrentRequests = 4;

    /// <summary>50 updates have been up to 900 KB.</summary>
    internal const int MaxResponseBytes = 32 * 1024 * 1024;

    /// <summary>
    /// The revisions to ask for. WHY a list: a request names an exact revision, and the catalog doesn't say which one it
    /// shows. Of one month's 37,946 drivers 34,868 were at 200, all others but one at 201 to 203 (2026-12-22).
    /// </summary>
    private static readonly int[] _revisions = [200, 201, 202, 203, 204, 205, 1, 100, 101];

    private const string Namespace = "http://www.microsoft.com/SoftwareDistribution";
    private const string AuthNamespace = Namespace + "/Server/DssAuthWebService";
    private const string SyncPath = "/ServerSyncWebService/ServerSyncWebService.asmx";
    private const string AuthPath = "/DssAuthWebService/DssAuthWebService.asmx";
    private const string ServiceName = "Microsoft's update service";

    private static readonly XNamespace _soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace _sync = Namespace;
    private static readonly XNamespace _auth = AuthNamespace;
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _gate = new(MaxConcurrentRequests);
    private readonly Lock _loginLock = new();
    private Task<XElement>? _login;

    public SyncServiceClient(HttpMessageHandler? handler = null, Action<string>? log = null)
    {
        handler ??= new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.All,
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = _timeout };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"{ProductInfo.AsciiName}/{ProductInfo.Version}");
        _log = log;
    }

    /// <summary>
    /// The descriptions of <paramref name="ids"/>. An update the service doesn't know is not in the list.
    /// <c>Error</c> is set when some requests failed; the list then has what the others brought.
    /// </summary>
    public async Task<(IReadOnlyList<SyncUpdate> Updates, SourceException? Error)> GetAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0)
        {
            return ([], null);
        }

        var answers = await Task.WhenAll(ids.Distinct().Chunk(UpdatesPerRequest).Select(async part =>
        {
            var updates = new List<SyncUpdate>();
            try
            {
                await GetPartAsync(part, updates, cancellationToken).ConfigureAwait(false);
                return (Updates: updates, Error: (SourceException?)null);
            }
            catch (SourceException ex)
            {
                _log?.Invoke($"{ServiceName} failed: {ex.Message}");
                return (Updates: updates, Error: ex);
            }
        })).ConfigureAwait(false);
        return ([.. answers.SelectMany(a => a.Updates)], answers.Select(a => a.Error).FirstOrDefault(e => e is not null));
    }

    private async Task GetPartAsync(Guid[] ids, List<SyncUpdate> updates, CancellationToken ct)
    {
        IReadOnlyCollection<Guid> left = ids;
        foreach (int revision in _revisions)
        {
            var missing = await AskAsync(left, revision, updates, ct).ConfigureAwait(false);
            if (missing.Count > 0 && missing.Count < left.Count)
            {
                // The service answers all or nothing, so the ones it has are asked for again without the others.
                Guid[] present = [.. left.Except(missing)];
                if (await AskAsync(present, revision, updates, ct).ConfigureAwait(false) is { Count: > 0 })
                {
                    throw new SourceException($"{ServiceName} first had revision {revision} of an update and then did not.");
                }
            }

            left = missing;
            if (left.Count == 0)
            {
                return;
            }
        }

        _log?.Invoke($"{ServiceName} has no description of {string.Join(", ", left)}");
    }

    /// <returns>The updates that don't exist in this revision; the answer then has none of the others either.</returns>
    private async Task<IReadOnlySet<Guid>> AskAsync(IReadOnlyCollection<Guid> ids, int revision, List<SyncUpdate> updates, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            var login = LoginAsync(ct);
            var cookie = await login.ConfigureAwait(false);
            var body = new XElement(
                _sync + "GetUpdateData",
                cookie,
                new XElement(
                    _sync + "updateIds",
                    ids.Select(id => new XElement(
                        _sync + "UpdateIdentity",
                        new XElement(_sync + "UpdateID", id.ToString("D")),
                        new XElement(_sync + "RevisionNumber", revision)))));
            _log?.Invoke($"{ServiceName}: {ids.Count} updates, revision {revision}");
            var (answer, fault) = await PostAsync(SyncPath, Namespace + "/GetUpdateData", body, ct).ConfigureAwait(false);
            if (fault is null)
            {
                using (answer)
                {
                    updates.AddRange(SyncServiceParser.ParseUpdates(answer!, MaxResponseBytes, out var problems));
                    foreach (string problem in problems)
                    {
                        _log?.Invoke($"{ServiceName}: a driver description can't be read: {problem}");
                    }
                }

                return new HashSet<Guid>();
            }

            if (SyncServiceParser.MissingRevisions(fault) is { Count: > 0 } missing)
            {
                return missing.Intersect(ids).ToHashSet() is { Count: > 0 } ours
                    ? ours
                    : throw new SourceException($"{ServiceName} reports missing updates nobody asked for.");
            }

            if (attempt == 2)
            {
                throw new SourceException($"{ServiceName} refused a request: {Short(fault)}");
            }

            // Most likely the login ran out; a new one is worth exactly one more try.
            ForgetLogin(login);
        }
    }

    private Task<XElement> LoginAsync(CancellationToken ct)
    {
        lock (_loginLock)
        {
            // WHY a failed one is not kept: the next request may well get through.
            return _login is { IsFaulted: false, IsCanceled: false } running ? running : _login = LoginOnceAsync(ct);
        }
    }

    private void ForgetLogin(Task<XElement> used)
    {
        lock (_loginLock)
        {
            if (_login == used)
            {
                _login = null;
            }
        }
    }

    private async Task<XElement> LoginOnceAsync(CancellationToken ct)
    {
        string account = Guid.NewGuid().ToString("D");
        var first = await PostForXmlAsync(
            AuthPath,
            AuthNamespace + "/GetAuthorizationCookie",
            new XElement(_auth + "GetAuthorizationCookie", new XElement(_auth + "accountName", account), new XElement(_auth + "accountGuid", account)),
            ct).ConfigureAwait(false);
        var second = await PostForXmlAsync(
            SyncPath,
            Namespace + "/GetCookie",
            new XElement(
                _sync + "GetCookie",
                new XElement(
                    _sync + "authCookies",
                    new XElement(
                        _sync + "AuthorizationCookie",
                        new XElement(_sync + "PlugInId", Value(first, "PlugInId")),
                        new XElement(_sync + "CookieData", Value(first, "CookieData")))),
                new XElement(_sync + "protocolVersion", "1.20")),
            ct).ConfigureAwait(false);
        return new XElement(
            _sync + "cookie",
            new XElement(_sync + "Expiration", Value(second, "Expiration")),
            new XElement(_sync + "EncryptedData", Value(second, "EncryptedData")));
    }

    private static string Value(XDocument answer, string name) =>
        answer.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value is { Length: > 0 } value
            ? value
            : throw new SourceException($"{ServiceName} sent an unexpected login answer (no {name}).");

    private async Task<XDocument> PostForXmlAsync(string path, string action, XElement body, CancellationToken ct)
    {
        var (answer, fault) = await PostAsync(path, action, body, ct).ConfigureAwait(false);
        if (fault is not null)
        {
            throw new SourceException($"{ServiceName} refused the login: {Short(fault)}");
        }

        using (answer)
        {
            return Oem.SafeXml.Load(answer!, MaxResponseBytes, $"{ServiceName} login");
        }
    }

    /// <summary>The answer's body, or the text of the fault the service answered with (HTTP 500).</summary>
    private async Task<(MemoryStream? Answer, string? Fault)> PostAsync(string path, string action, XElement body, CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://{Host}{path}");
        string envelope = new XDocument(new XElement(_soap + "Envelope", new XElement(_soap + "Body", body))).ToString(SaveOptions.DisableFormatting);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    // WHY our own deadline: with ResponseHeadersRead, HttpClient.Timeout only covers the headers.
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    deadline.CancelAfter(_timeout);
                    using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new StringContent(envelope, Encoding.UTF8, "text/xml") };
                    request.Headers.Add("SOAPAction", $"\"{action}\"");
                    using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                    if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.InternalServerError))
                    {
                        throw new SourceException($"{ServiceName} answered {(int)response.StatusCode}.");
                    }

                    var content = await HttpBody.ReadAsync(response.Content, MaxResponseBytes, ServiceName, deadline.Token).ConfigureAwait(false);
                    return response.StatusCode == HttpStatusCode.OK
                        ? (content, null)
                        : (null, Encoding.UTF8.GetString(content.GetBuffer(), 0, (int)content.Length));
                }
                catch (Exception ex) when (attempt < 2 && CatalogClient.IsTransient(ex, cancellationToken))
                {
                    // One retry, as for the catalog's pages.
                }
                catch (Exception ex) when (CatalogClient.IsTransient(ex, cancellationToken))
                {
                    throw new SourceException($"{ServiceName} request failed ({ex.Message})", ex);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The fault's own message; the rest of it is wrapping.</summary>
    private static string Short(string fault)
    {
        int start = fault.IndexOf("<Message>", StringComparison.Ordinal);
        string text = start < 0 ? fault : fault[(start + 9)..];
        int end = text.IndexOf('<', StringComparison.Ordinal);
        text = end > 0 ? text[..end] : text;
        return text.Length > 300 ? text[..300] : text;
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }
}
