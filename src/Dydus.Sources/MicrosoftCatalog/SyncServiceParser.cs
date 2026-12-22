using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Dydus.Core.Drivers;
using Dydus.Sources.Oem;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// Reads the answers of Microsoft's update sync service (open specification MS-WSUSSS, "Windows Update Services:
/// Server-Server Protocol"): one XML document per answer, with the description of each update as XML text inside it,
/// or, when it is large, as a packed UTF-16 file (<c>XmlUpdateBlobCompressed</c>).
/// </summary>
internal static partial class SyncServiceParser
{
    /// <summary>The largest description seen has half a megabyte (a driver for a few hundred devices).</summary>
    internal const int MaxBlobBytes = 16 * 1024 * 1024;

    private const int RegexTimeoutMs = 2000;

    /// <summary>The updates of a <c>GetUpdateData</c> answer. One that can't be read is left out and named in <paramref name="problems"/>.</summary>
    /// <exception cref="SourceException">The answer itself is not what the service sends.</exception>
    public static IReadOnlyList<SyncUpdate> ParseUpdates(Stream answer, int maxCharacters, out IReadOnlyList<string> problems)
    {
        var xml = SafeXml.Load(answer, maxCharacters, "Microsoft's update service answer");
        var result = xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "GetUpdateDataResult")
            ?? throw new SourceException("Microsoft's update service sent an unexpected answer (no update data).");

        // The file addresses stand apart from the updates, by the file's SHA-1.
        var urls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var url in result.Descendants().Where(e => e.Name.LocalName == "ServerSyncUrlData"))
        {
            if (Child(url, "FileDigest")?.Value.Trim() is { Length: > 0 } digest && Child(url, "MUUrl")?.Value.Trim() is { Length: > 0 } address)
            {
                urls.TryAdd(digest, address);
            }
        }

        var updates = new List<SyncUpdate>();
        var unreadable = new List<string>();
        foreach (var data in result.Descendants().Where(e => e.Name.LocalName == "ServerSyncUpdateData"))
        {
            string? id = data.Descendants().FirstOrDefault(e => e.Name.LocalName == "UpdateID")?.Value;
            try
            {
                if (!Guid.TryParse(id, out var updateId))
                {
                    throw new SourceException("it has no update ID");
                }

                updates.Add(ParseUpdate(Blob(data), updateId, urls));
            }
            catch (SourceException ex)
            {
                unreadable.Add($"{id}: {ex.Message}");
            }
        }

        problems = unreadable;
        return updates;
    }

    private static XDocument Blob(XElement data)
    {
        if (Child(data, "XmlUpdateBlob")?.Value is { Length: > 0 } text)
        {
            using var plain = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
            return SafeXml.Load(plain, MaxBlobBytes, "the driver description");
        }

        if (Child(data, "XmlUpdateBlobCompressed")?.Value is not { Length: > 0 } packed)
        {
            throw new SourceException("it has no description");
        }

        byte[] cabinet;
        try
        {
            cabinet = Convert.FromBase64String(packed);
        }
        catch (FormatException ex)
        {
            throw new SourceException("its packed description is damaged", ex);
        }

        // WHY decoded here: the file is UTF-16 without a byte order mark, which an XML reader would have to guess.
        string unpacked = System.Text.Encoding.Unicode.GetString(MemoryCabinet.Unpack(cabinet, MaxBlobBytes)).TrimStart('\uFEFF');
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(XmlDeclaration().Replace(unpacked, "", 1)));
        return SafeXml.Load(stream, MaxBlobBytes, "the driver description");
    }

    private static SyncUpdate ParseUpdate(XDocument xml, Guid updateId, Dictionary<string, string> urls)
    {
        var root = xml.Root!;
        string? own = root.Elements().FirstOrDefault(e => e.Name.LocalName == "UpdateIdentity")?.Attribute("UpdateID")?.Value;
        if (!Guid.TryParse(own, out var ownId) || ownId != updateId)
        {
            throw new SourceException($"its description is of {own ?? "no update"}");
        }

        var titles = root.Descendants().Where(e => e.Name.LocalName == "LocalizedProperties").ToList();
        string title = (titles.FirstOrDefault(t => Child(t, "Language")?.Value == "en") ?? titles.FirstOrDefault()) is { } properties
            ? Child(properties, "Title")?.Value.Trim() ?? ""
            : "";
        if (title.Length == 0)
        {
            throw new SourceException("it has no title");
        }

        // WHY grouped: each entry is one hardware ID and names version, date and provider itself.
        var drivers = root.Descendants()
            .Where(e => e.Name.LocalName == "WindowsDriverMetaData")
            .Select(ParseEntry)
            .GroupBy(e => (e.Version, e.Date))
            .Select(g => new DriverMetadata.Driver(
                g.Key.Version,
                g.Key.Date,
                g.First().Provider,
                g.First().Manufacturer,
                g.First().Class,
                g.SelectMany(e => e.Architectures.Select(a => (Architecture: a, e.HardwareId)))
                    .GroupBy(x => x.Architecture, StringComparer.Ordinal)
                    .ToDictionary(
                        a => a.Key,
                        IReadOnlyList<string> (a) => [.. a.Select(x => x.HardwareId).Distinct(StringComparer.OrdinalIgnoreCase)],
                        StringComparer.Ordinal)))
            .ToList();
        if (drivers.Count == 0)
        {
            throw new SourceException("it describes no driver");
        }

        var files = root.Descendants()
            .Where(e => e.Name.LocalName == "File")
            .Select(f =>
            {
                string? sha1 = f.Attribute("DigestAlgorithm")?.Value is "SHA1" ? f.Attribute("Digest")?.Value : null;
                return new SyncFile(
                    f.Attribute("FileName")?.Value,
                    sha1,
                    f.Elements().FirstOrDefault(d => d.Name.LocalName == "AdditionalDigest" && d.Attribute("Algorithm")?.Value == "SHA256")?.Value.Trim(),
                    sha1 is null ? null : urls.GetValueOrDefault(sha1));
            })
            .ToList();
        return new SyncUpdate(new DriverMetadata(updateId, title, drivers), files);
    }

    private sealed record Entry(string HardwareId, string Version, DateOnly Date, string? Provider, string? Manufacturer, string? Class, IReadOnlyList<string> Architectures);

    private static Entry ParseEntry(XElement entry)
    {
        string Required(string name) =>
            entry.Attribute(name)?.Value.Trim() is { Length: > 0 } value ? value : throw new SourceException($"an entry has no {name}");
        string? Optional(string name) => entry.Attribute(name)?.Value.Trim() is { Length: > 0 } value ? value : null;

        // "amd64.10.0": the architecture, then the Windows version, which is always 10.0 for the drivers of today. The build
        // is not there; it comes from the products the catalog's search names.
        var architectures = entry.Elements()
            .Where(e => e.Name.LocalName == "FeatureScore")
            .Select(e => e.Attribute("OperatingSystem")?.Value.Split('.')[0].Trim().ToLowerInvariant())
            .OfType<string>()
            .Where(a => a.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return DateOnly.TryParseExact(Required("DriverVerDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? new Entry(Required("HardwareID"), Required("DriverVerVersion"), date, Optional("Provider"), Optional("Manufacturer"), Optional("Class"), architectures)
            : throw new SourceException("an entry has an unreadable driver date");
    }

    /// <summary>The host in the service's file addresses. It answers over HTTP only.</summary>
    private const string HttpOnlyHost = "download.windowsupdate.com";

    /// <summary>Serves the same paths over HTTPS; the catalog's own download dialog names it.</summary>
    private const string HttpsHost = "catalog.s.download.windowsupdate.com";

    /// <summary>
    /// The one file of an update. WHY so strict (exactly one file, a known host, SHA-256 required): this decides what gets
    /// downloaded and later installed with admin rights, so anything unexpected fails instead of being guessed.
    /// </summary>
    /// <exception cref="SourceException">The update doesn't describe exactly one allowed file.</exception>
    public static PackageDownload ToDownload(SyncUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        string id = update.Metadata.UpdateId.ToString("D", CultureInfo.InvariantCulture);
        if (update.Files.Count != 1)
        {
            throw new SourceException($"Microsoft's update service lists {update.Files.Count} files for {id}; only single-file driver packages are supported.");
        }

        var file = update.Files[0];
        if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https")
            || !url.IsDefaultPort
            || url.UserInfo.Length > 0
            || url.Query.Length > 0
            || !(string.Equals(url.Host, HttpOnlyHost, StringComparison.OrdinalIgnoreCase) || MicrosoftUpdateCatalogSource.DownloadHosts.Contains(url.Host)))
        {
            throw new SourceException($"Microsoft's update service names an address for {id} that is not allowed: {file.Url ?? "none"}");
        }

        var secure = new UriBuilder(url) { Scheme = Uri.UriSchemeHttps, Host = HttpsHost, Port = -1 }.Uri;
        return CatalogParser.ToDownload(secure, Uri.UnescapeDataString(secure.Segments[^1]), file.Sha256, file.Sha1, update.Metadata.UpdateId);
    }

    /// <summary>
    /// The updates a fault names as missing in the asked revision, or null when the fault is about something else:
    /// "GetUpdateData could not return all requested Update Ids. ... Missing Revisions: 098fc178-...-cc905026fb41.200,...".
    /// </summary>
    public static IReadOnlySet<Guid>? MissingRevisions(string fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        int start = fault.IndexOf("Missing Revisions:", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        try
        {
            return MissingRevision().Matches(fault[start..]).Select(m => Guid.Parse(m.Groups["id"].ValueSpan, CultureInfo.InvariantCulture)).ToHashSet();
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    internal static XElement? Child(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    [GeneratedRegex(@"^\s*<\?xml[^>]*\?>", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex XmlDeclaration();

    [GeneratedRegex(@"(?<id>[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12})\.\d+", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MissingRevision();
}
