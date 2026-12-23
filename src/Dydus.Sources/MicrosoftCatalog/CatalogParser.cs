using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Dydus.Core.Drivers;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>One row of a catalog search result page.</summary>
internal sealed record CatalogSearchRow(
    Guid UpdateId,
    string Title,
    string Products,
    string Classification,
    DateOnly? LastUpdated,
    string Version,
    long? SizeBytes);

/// <summary>The first page of a catalog search.</summary>
/// <param name="Total">How many matches the page says there are, at most <see cref="MaxTotal"/>. Null when it doesn't say.</param>
internal sealed record CatalogSearchPage(IReadOnlyList<CatalogSearchRow> Rows, int? Total)
{
    /// <summary>The catalog looks at no more matches than this, whatever the search finds.</summary>
    public const int MaxTotal = 1000;

    /// <summary>
    /// Whether there may be matches the catalog left out. WHY it matters: it picks the 1000 first and sorts only those, so
    /// the newest driver can be missing from a page sorted by date (seen 2026-12-23: 47 of 57 result pages of one PC were
    /// cut, and an AX210 driver half a year newer than the first row was not on its page).
    /// </summary>
    public bool IsCut => Total is { } total ? total >= MaxTotal : Rows.Count >= MicrosoftUpdateCatalogSource.RowsPerPage;
}

/// <summary>The driver part of a catalog update's details page.</summary>
internal sealed record CatalogUpdateDetails(
    Guid UpdateId,
    string Title,
    string Version,
    DateOnly Date,
    string? Provider,
    string? Manufacturer,
    string? DriverClass,
    IReadOnlyList<string> Architectures,
    IReadOnlyList<string> HardwareIds);

/// <summary>
/// Extracts data from catalog HTML by the page's stable element ids.
/// WHY no HTML library: the pages are machine-generated with fixed ids, and a few bounded regexes
/// (with match timeouts) are a smaller attack surface than a full HTML parser on untrusted input.
/// Anything unexpected throws <see cref="SourceException"/>: a silent partial parse could hide updates.
/// </summary>
internal static partial class CatalogParser
{
    private const int RegexTimeoutMs = 2000;

    /// <summary>
    /// WHY this exists: when the catalog is overloaded or rate-limits a client, it answers 200 OK with a
    /// search page whose results container is empty and that has no "no results" note. Seen 2026-11-29
    /// after a burst of about 400 requests: queries that had just returned 25 rows came back like this.
    /// It must never be read as "zero results", or every device would silently look up to date.
    /// </summary>
    public static bool IsBusyPage(string html) =>
        !html.Contains("id=\"ctl00_catalogBody_noResults\"", StringComparison.Ordinal)
        && EmptyResultsContainer().IsMatch(html);

    /// <summary>The rows and the number of matches the page names ("1 - 25 of 1000 (page 1 of 40)").</summary>
    public static CatalogSearchPage ParseSearchPage(string html)
    {
        var rows = ParseSearch(html);
        return new CatalogSearchPage(
            rows,
            MatchCount().Match(html) is { Success: true } m && int.TryParse(m.Groups["n"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int total) ? total : null);
    }

    /// <summary>Empty when the page says there are no results.</summary>
    public static IReadOnlyList<CatalogSearchRow> ParseSearch(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        if (html.Contains("id=\"ctl00_catalogBody_noResults\"", StringComparison.Ordinal))
        {
            return [];
        }

        if (IsBusyPage(html))
        {
            throw new SourceException("Microsoft Update Catalog is busy or rate-limiting requests (empty result page). Try again later.");
        }

        if (!html.Contains("id=\"ctl00_catalogBody_updateMatches\"", StringComparison.Ordinal))
        {
            throw new SourceException("Microsoft Update Catalog returned an unexpected search page (no results table).");
        }

        var cells = new Dictionary<Guid, Dictionary<int, string>>();
        var order = new List<Guid>();
        foreach (Match m in SearchCell().Matches(html))
        {
            var id = Guid.Parse(m.Groups["id"].ValueSpan, CultureInfo.InvariantCulture);
            if (!cells.TryGetValue(id, out var row))
            {
                row = [];
                cells[id] = row;
                order.Add(id);
            }

            row[int.Parse(m.Groups["col"].ValueSpan, CultureInfo.InvariantCulture)] = m.Groups["v"].Value;
        }

        var rows = new List<CatalogSearchRow>(order.Count);
        foreach (var id in order)
        {
            var row = cells[id];
            if (!row.TryGetValue(1, out var title) || !row.TryGetValue(5, out var version))
            {
                throw new SourceException($"Microsoft Update Catalog search row {id} is missing its title or version.");
            }

            rows.Add(new CatalogSearchRow(
                id,
                Text(title),
                Text(row.GetValueOrDefault(2, "")),
                Text(row.GetValueOrDefault(3, "")),
                ParseDate(Text(row.GetValueOrDefault(4, ""))),
                Text(version),
                row.TryGetValue(6, out var size) && OriginalSize().Match(size) is { Success: true } s
                    && long.TryParse(s.Groups["v"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes)
                    ? bytes
                    : null));
        }

        if (rows.Count == 0)
        {
            throw new SourceException("Microsoft Update Catalog search page has a results table but no rows could be read.");
        }

        return rows;
    }

    public static CatalogUpdateDetails ParseDetails(string html, Guid updateId)
    {
        ArgumentNullException.ThrowIfNull(html);
        var spans = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in DetailSpan().Matches(html))
        {
            spans.TryAdd(m.Groups["k"].Value, Text(m.Groups["v"].Value));
        }

        string Required(string key) =>
            spans.TryGetValue(key, out var v) && v.Length > 0
                ? v
                : throw new SourceException($"Microsoft Update Catalog details for {updateId} have no '{key}'.");

        string? Optional(string key) => spans.TryGetValue(key, out var v) && v.Length > 0 && v != "n/a" ? v : null;

        if (spans.TryGetValue("UpdateID", out var pageId) && !string.Equals(pageId, updateId.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            throw new SourceException($"Microsoft Update Catalog returned details for {pageId} instead of {updateId}.");
        }

        var date = ParseDate(Required("versionDate"))
            ?? throw new SourceException($"Microsoft Update Catalog details for {updateId} have an unreadable driver date.");

        var archMatch = ArchitectureBlock().Match(html);
        var architectures = archMatch.Success
            ? Text(archMatch.Groups["v"].Value)
                .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(InfArchitecture)
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToList()
            : [];

        int start = html.IndexOf("id=\"driverhwIDs\"", StringComparison.Ordinal);
        int end = start < 0 ? -1 : html.IndexOf("id=\"ScopedViewHandler_labelSupportedUpdateIDs\"", start, StringComparison.Ordinal);
        if (start < 0 || end < 0)
        {
            throw new SourceException($"Microsoft Update Catalog details for {updateId} have no hardware ID list.");
        }

        var hardwareIds = HardwareIdItem().Matches(html[start..end])
            .Select(m => Text(m.Groups["v"].Value))
            .Where(id => id.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new CatalogUpdateDetails(
            updateId,
            Required("titleText"),
            Required("version"),
            date,
            Optional("driverProvider"),
            Optional("manufacturer"),
            Optional("driverClass"),
            architectures,
            hardwareIds);
    }

    /// <summary>
    /// Reads the files of one update from the download dialog. The page carries them in a script block
    /// (<c>downloadInformation[0].files[i].url = '...'</c>, <c>.digest</c> = SHA-1, <c>.sha256</c> = SHA-256, both
    /// base64, <c>.fileName</c>; recorded 2026-11-29). WHY so strict (one update, HTTPS, allowlisted host, SHA-256
    /// required, file name equal to the URL's last segment): this decides what gets downloaded and later installed
    /// with admin rights, so anything unexpected fails instead of being guessed.
    /// </summary>
    public static IReadOnlyList<PackageDownload> ParseDownloadDialog(string html, Guid updateId)
    {
        ArgumentNullException.ThrowIfNull(html);
        var updates = DownloadUpdateId().Matches(html);
        if (updates.Count != 1
            || updates[0].Groups["u"].Value != "0"
            || !Guid.TryParse(updates[0].Groups["v"].ValueSpan, out var pageId)
            || pageId != updateId)
        {
            throw new SourceException($"Microsoft Update Catalog download dialog for {updateId} does not describe exactly that one update.");
        }

        var files = new SortedDictionary<int, Dictionary<string, string>>();
        foreach (Match m in DownloadFileField().Matches(html))
        {
            if (m.Groups["u"].Value != "0")
            {
                throw new SourceException($"Microsoft Update Catalog download dialog for {updateId} lists files of another update.");
            }

            int index = int.Parse(m.Groups["f"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
            if (!files.TryGetValue(index, out var fields))
            {
                fields = new Dictionary<string, string>(StringComparer.Ordinal);
                files[index] = fields;
            }

            if (!fields.TryAdd(m.Groups["k"].Value, m.Groups["v"].Value))
            {
                throw new SourceException($"Microsoft Update Catalog download dialog for {updateId} repeats '{m.Groups["k"].Value}' for file {index}.");
            }
        }

        if (files.Count == 0)
        {
            throw new SourceException($"Microsoft Update Catalog download dialog for {updateId} lists no files.");
        }

        return files.Values.Select(f => ToDownload(f, updateId)).ToList();
    }

    private static PackageDownload ToDownload(Dictionary<string, string> fields, Guid updateId)
    {
        string Field(string key) =>
            fields.TryGetValue(key, out var v) && v.Length > 0
                ? v
                : throw new SourceException($"Microsoft Update Catalog download for {updateId} has no '{key}'.");

        if (!Uri.TryCreate(Field("url"), UriKind.Absolute, out var url)
            || url.Scheme != Uri.UriSchemeHttps
            || !url.IsDefaultPort
            || url.UserInfo.Length > 0
            || !MicrosoftUpdateCatalogSource.DownloadHosts.Contains(url.Host))
        {
            throw new SourceException($"Microsoft Update Catalog download for {updateId} points to a URL that is not allowed: {Field("url")}");
        }

        return ToDownload(url, Field("fileName"), Field("sha256"), fields.GetValueOrDefault("digest"), updateId);
    }

    /// <summary>
    /// The checks every download of a catalog update has to pass, whichever of Microsoft's answers named it: a plain file
    /// name equal to the address's last segment, and a SHA-256.
    /// </summary>
    internal static PackageDownload ToDownload(Uri url, string fileName, string? sha256, string? sha1, Guid updateId)
    {
        if (fileName.Length > 255
            || fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || fileName.Trim('.').Length == 0
            || !string.Equals(fileName, Uri.UnescapeDataString(url.Segments[^1]), StringComparison.OrdinalIgnoreCase))
        {
            throw new SourceException($"Microsoft Update Catalog download for {updateId} has an unexpected file name: {fileName}");
        }

        return new PackageDownload(url, fileName, Digest(sha256 ?? "", 32, updateId), string.IsNullOrEmpty(sha1) ? null : Digest(sha1, 20, updateId));
    }

    private static byte[] Digest(string base64, int length, Guid updateId)
    {
        var bytes = new byte[length];
        return Convert.TryFromBase64String(base64, bytes, out int written) && written == length
            ? bytes
            : throw new SourceException($"Microsoft Update Catalog download for {updateId} has an unreadable {length * 8}-bit digest.");
    }

    /// <summary>Catalog dates are US format, e.g. <c>4/13/2026</c>.</summary>
    internal static DateOnly? ParseDate(string text) =>
        DateOnly.TryParseExact(text, "M/d/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static string? InfArchitecture(string catalogArch) => catalogArch.ToUpperInvariant() switch
    {
        "AMD64" or "X64" => "amd64",
        "ARM64" => "arm64",
        "X86" => "x86",
        "ARM" => "arm",
        _ => null,
    };

    /// <summary>Strips tags, decodes entities and collapses whitespace.</summary>
    private static string Text(string html) =>
        Whitespace().Replace(WebUtility.HtmlDecode(Tag().Replace(html, " ")), " ").Trim();

    [GeneratedRegex(
        @"id=""ctl00_catalogBody_searchDuration""[^>]*>\s*\d+\s*-\s*\d+ of (?<n>\d+)\b",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexTimeoutMs)]
    private static partial Regex MatchCount();

    [GeneratedRegex(
        """id="(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})_C(?<col>[1-6])_R\d+">(?<v>.*?)</td>""",
        RegexOptions.Singleline | RegexOptions.CultureInvariant,
        RegexTimeoutMs)]
    private static partial Regex SearchCell();

    [GeneratedRegex("""<div id="tableContainer" class="resultsBackGround">\s*</div>""", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex EmptyResultsContainer();

    [GeneratedRegex("""_originalSize">\s*(?<v>\d+)\s*<""", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex OriginalSize();

    [GeneratedRegex("""<span id="ScopedViewHandler_(?<k>\w+)"[^>]*>(?<v>[^<]*)</span>""", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex DetailSpan();

    [GeneratedRegex("""id="archDiv">\s*<span[^>]*>[^<]*</span>(?<v>[^<]*)</div>""", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex ArchitectureBlock();

    [GeneratedRegex("""<div style="padding-bottom: 0.3em;">(?<v>[^<]*)</div>""", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HardwareIdItem();

    [GeneratedRegex(
        """downloadInformation\[(?<u>\d{1,3})\]\.updateID\s*=\s*'(?<v>[^'\\\r\n]*)';""",
        RegexOptions.CultureInvariant,
        RegexTimeoutMs)]
    private static partial Regex DownloadUpdateId();

    [GeneratedRegex(
        """downloadInformation\[(?<u>\d{1,3})\]\.files\[(?<f>\d{1,3})\]\.(?<k>url|digest|sha256|fileName)\s*=\s*'(?<v>[^'\\\r\n]*)';""",
        RegexOptions.CultureInvariant,
        RegexTimeoutMs)]
    private static partial Regex DownloadFileField();

    [GeneratedRegex("<[^>]*>", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex Whitespace();
}
