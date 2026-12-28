using System.Globalization;
using System.Net;
using System.Xml.Linq;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

/// <summary>
/// Answers like Microsoft's sync service: a login in two steps, then all asked updates or, when one doesn't exist in the
/// asked revision, a fault that names the missing ones.
/// </summary>
internal sealed class FakeSyncService : HttpMessageHandler
{
    private static readonly XNamespace _ns = "http://www.microsoft.com/SoftwareDistribution";
    private readonly Dictionary<Guid, (XElement Data, int Revision)> _updates = [];
    private readonly List<XElement> _urls = [];

    /// <summary>What was asked for, in order. A login is not in here, see <see cref="Logins"/>.</summary>
    public List<(IReadOnlyList<Guid> Ids, int Revision)> Asked { get; } = [];

    public int Logins { get; private set; }

    /// <summary>Set: every request gets this status and no body.</summary>
    public HttpStatusCode? Down { get; set; }

    /// <summary>Set: every request fails with this, as if nothing answered.</summary>
    public Exception? Unreachable { get; set; }

    /// <summary>Set: a request for updates is answered only after this.</summary>
    public Task? Held { get; set; }

    /// <summary>Every request that arrived, logins too.</summary>
    public int Requests { get; private set; }

    /// <summary>The next requests for updates get this fault text instead of an answer.</summary>
    public Queue<string> Faults { get; } = new();

    /// <summary>The updates of a recorded answer (<c>tests/fixtures/catalog/</c>).</summary>
    public FakeSyncService AddRecorded(string fixture, int revision = 200)
    {
        var xml = XDocument.Parse(Fixtures.Catalog(fixture));
        _urls.AddRange(xml.Descendants(_ns + "ServerSyncUrlData"));
        foreach (var data in xml.Descendants(_ns + "ServerSyncUpdateData"))
        {
            _updates[Guid.Parse(data.Descendants(_ns + "UpdateID").First().Value, CultureInfo.InvariantCulture)] = (data, revision);
        }

        return this;
    }

    /// <summary>A made-up update in the shape of a recorded one.</summary>
    public Guid Add(string title, string version, string date, string[] hardwareIds, string system = "amd64.10.0", int revision = 200, Guid? id = null, byte[]? package = null)
    {
        var updateId = id ?? Guid.NewGuid();
        XNamespace upd = "http://schemas.microsoft.com/msus/2002/12/Update", drv = "http://schemas.microsoft.com/msus/2002/12/UpdateHandlers/WindowsDriver";
        string sha1 = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(updateId.ToByteArray())[..20]);
        string file = $"{updateId:D}_00.cab";
        var description = new XElement(
            upd + "Update",
            new XElement(upd + "UpdateIdentity", new XAttribute("UpdateID", updateId), new XAttribute("RevisionNumber", revision)),
            new XElement(upd + "LocalizedPropertiesCollection", new XElement(upd + "LocalizedProperties", new XElement(upd + "Language", "en"), new XElement(upd + "Title", title))),
            new XElement(upd + "ApplicabilityRules", new XElement(upd + "Metadata", hardwareIds.Select(h => new XElement(
                drv + "WindowsDriverMetaData",
                new XAttribute("HardwareID", h),
                new XAttribute("DriverVerDate", date),
                new XAttribute("DriverVerVersion", version),
                new XAttribute("Class", "Other Hardware"),
                new XAttribute("Provider", "Maker"),
                new XElement(drv + "FeatureScore", new XAttribute("OperatingSystem", system)))))),
            new XElement(upd + "Files", new XElement(
                upd + "File",
                new XAttribute("Digest", sha1),
                new XAttribute("DigestAlgorithm", "SHA1"),
                new XAttribute("FileName", $"{updateId:D}.cab"),
                new XElement(upd + "AdditionalDigest", new XAttribute("Algorithm", "SHA256"), Convert.ToBase64String(package is null ? new byte[32] : System.Security.Cryptography.SHA256.HashData(package))))));
        _urls.Add(new XElement(_ns + "ServerSyncUrlData", new XElement(_ns + "FileDigest", sha1), new XElement(_ns + "MUUrl", "http://download.windowsupdate.com/d/msdownload/update/driver/drvs/2026/01/" + file)));
        _updates[updateId] = (
            new XElement(
                _ns + "ServerSyncUpdateData",
                new XElement(_ns + "Id", new XElement(_ns + "UpdateID", updateId), new XElement(_ns + "RevisionNumber", revision)),
                new XElement(_ns + "XmlUpdateBlob", description.ToString(SaveOptions.DisableFormatting))),
            revision);
        return updateId;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Assert.Equal($"https://{SyncServiceClient.Host}", request.RequestUri!.GetLeftPart(UriPartial.Authority));
        string body = await request.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (Held is { } held && body.Contains("GetUpdateData", StringComparison.Ordinal))
        {
            await held.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        lock (_updates)
        {
            Requests++;
            if (Unreachable is { } failure)
            {
                throw failure;
            }

            return Down is { } status ? new HttpResponseMessage(status) : Answer(request.Headers.GetValues("SOAPAction").Single().Trim('"').Split('/')[^1], XDocument.Parse(body));
        }
    }

    private HttpResponseMessage Answer(string action, XDocument body)
    {
        switch (action)
        {
            case "GetAuthorizationCookie":
                Logins++;
                return Xml("<r><PlugInId>15</PlugInId><CookieData>AAAA</CookieData></r>");
            case "GetCookie":
                Assert.Equal("AAAA", body.Descendants().Single(e => e.Name.LocalName == "CookieData").Value);
                return Xml("<r><Expiration>2026-12-23T00:00:00Z</Expiration><EncryptedData>BBBB</EncryptedData></r>");
            default:
                Assert.Equal("GetUpdateData", action);
                Assert.Equal("BBBB", body.Descendants().Single(e => e.Name.LocalName == "EncryptedData").Value);
                break;
        }

        if (Faults.TryDequeue(out var fault))
        {
            return Fault(fault);
        }

        var ids = body.Descendants(_ns + "UpdateID").Select(e => Guid.Parse(e.Value, CultureInfo.InvariantCulture)).ToList();
        int revision = int.Parse(body.Descendants(_ns + "RevisionNumber").First().Value, CultureInfo.InvariantCulture);
        Asked.Add((ids, revision));
        var missing = ids.Where(id => !_updates.TryGetValue(id, out var u) || u.Revision != revision).ToList();
        if (missing.Count > 0)
        {
            return Fault($"Missing results error: GetUpdateData could not return all requested Update Ids.  Requested {ids.Count} returned {ids.Count - missing.Count} (test content removed: 0). Missing Revisions: {string.Join(",", missing.Select(m => $"{m:D}.{revision}"))}");
        }

        return Xml(new XElement(
            _ns + "GetUpdateDataResponse",
            new XElement(_ns + "GetUpdateDataResult", new XElement(_ns + "updates", ids.Select(id => _updates[id].Data)), new XElement(_ns + "fileUrls", _urls))).ToString(SaveOptions.DisableFormatting));
    }

    private static HttpResponseMessage Xml(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent($"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body>{body}</s:Body></s:Envelope>"),
    };

    private static HttpResponseMessage Fault(string message) => new(HttpStatusCode.InternalServerError)
    {
        Content = new StringContent($"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><s:Fault><detail><ErrorCode>InternalServerError</ErrorCode><Message>{message}</Message></detail></s:Fault></s:Body></s:Envelope>"),
    };
}
