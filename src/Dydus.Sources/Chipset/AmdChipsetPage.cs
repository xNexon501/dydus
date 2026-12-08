using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Dydus.Sources.Gpu;

namespace Dydus.Sources.Chipset;

/// <summary>AMD's current chipset package as its support page lists it.</summary>
/// <param name="Revision">The package revision, e.g. 8.11.26.148 (also the version of the setup inside it).</param>
/// <param name="Url">The download, always <c>https://drivers.amd.com/drivers/amd_chipset_software_&lt;revision&gt;.exe</c>.</param>
public sealed record AmdChipsetRelease(Version Revision, DateOnly Date, Uri Url)
{
    public string FileName => Url.Segments[^1];
}

/// <summary>
/// AMD's chipset package from its support web page. AMD publishes no manifest for it (the one AMD Software reads lists
/// only graphics drivers), so the page is read as text: one fixed page, the AM5 X870E one, because the same package
/// serves every AM4 and AM5 chipset (seen 2026-12-08: the B550 and X870E pages link the same 8.11.26.148 file).
/// </summary>
public static partial class AmdChipsetPage
{
    public const string SourceName = "AMD chipset package";

    public static readonly Uri PageUri = new("https://www.amd.com/en/support/downloads/drivers.html/chipsets/am5/x870e.html");

    /// <summary>The page and the download host. WHY no other host: the page links the package on drivers.amd.com directly.</summary>
    public static readonly IReadOnlySet<string> Hosts = new HashSet<string>(["www.amd.com", "drivers.amd.com"], StringComparer.OrdinalIgnoreCase);

    /// <summary>WHY 2 MiB: the page was 180 KB on 2026-12-08.</summary>
    public const int MaxPageBytes = 2 << 20;

    /// <summary>
    /// Reads the page and returns the package for the running Windows (11 or 10).
    /// </summary>
    /// <exception cref="SourceException">The page could not be fetched or no longer has the expected layout.</exception>
    public static Task<AmdChipsetRelease> FetchAsync(bool windows11, Action<string>? log, CancellationToken ct) =>
        FetchAsync(windows11, handler: null, log, ct);

    internal static async Task<AmdChipsetRelease> FetchAsync(bool windows11, HttpMessageHandler? handler, Action<string>? log, CancellationToken ct)
    {
        using var client = new VendorHttpClient("AMD", Hosts, MaxPageBytes, handler, log: log);
        return await client.GetAsync(PageUri, html => Parse(html, windows11), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The "AMD Chipset Drivers" entry in the page's section for Windows 11 or Windows 10 (64-bit): exactly one, with a
    /// revision, a release date and a download link that names that same revision on drivers.amd.com. Anything else
    /// is a layout change DYDUŚ doesn't guess around.
    /// </summary>
    /// <exception cref="SourceException">The section or the entry is missing, appears twice, or its fields don't agree.</exception>
    public static AmdChipsetRelease Parse(string html, bool windows11)
    {
        ArgumentNullException.ThrowIfNull(html);
        if (html.Length > MaxPageBytes)
        {
            throw new SourceException($"AMD's chipset page is larger than {MaxPageBytes} bytes.");
        }

        string windows = windows11 ? "Windows 11 - 64-Bit Edition" : "Windows 10 - 64-Bit Edition";
        var headers = SectionHeader().Matches(html);
        var section = headers.Where(h => WebUtility.HtmlDecode(h.Groups["os"].Value).Trim() == windows).ToList();
        if (section.Count != 1)
        {
            throw new SourceException($"AMD's chipset page has {section.Count} sections for {windows}.");
        }

        int start = section[0].Index + section[0].Length;
        int end = headers.FirstOrDefault(h => h.Index > start) is { } next ? next.Index : html.Length;
        var entries = Article().Matches(html[start..end])
            .Where(a => WebUtility.HtmlDecode(Heading().Match(a.Value).Groups["name"].Value).Trim() == "AMD Chipset Drivers")
            .ToList();
        if (entries.Count != 1)
        {
            throw new SourceException($"AMD's chipset page lists {entries.Count} chipset packages for {windows}.");
        }

        string entry = entries[0].Value;
        string revisionText = Field(entry, "Revision Number");
        string dateText = Field(entry, "Release Date");
        var links = Link().Matches(entry).Select(m => WebUtility.HtmlDecode(m.Groups["url"].Value)).Where(u => u.StartsWith("https://drivers.amd.com/", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
        if (!Regex.IsMatch(revisionText, @"^\d{1,5}(\.\d{1,5}){3}$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))
            || !Version.TryParse(revisionText, out var revision))
        {
            throw new SourceException($"AMD's chipset page gives an unexpected revision: '{revisionText}'.");
        }

        if (!DateOnly.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new SourceException($"AMD's chipset page gives an unexpected release date: '{dateText}'.");
        }

        // WHY the exact link: the revision on the page and the file must be the same package, and nothing but
        // AMD's download server may be named.
        string expected = $"https://drivers.amd.com/drivers/amd_chipset_software_{revisionText}.exe";
        if (links.Count != 1 || !string.Equals(links[0], expected, StringComparison.Ordinal))
        {
            throw new SourceException($"AMD's chipset page links {string.Join(", ", links.DefaultIfEmpty("nothing"))}, not {expected}.");
        }

        return new AmdChipsetRelease(revision, date, new Uri(expected));
    }

    private static string Field(string entry, string label)
    {
        var fields = FieldValue().Matches(entry).Where(m => m.Groups["label"].Value.Trim() == label).ToList();
        return fields.Count == 1
            ? WebUtility.HtmlDecode(fields[0].Groups["value"].Value).Trim()
            : throw new SourceException($"AMD's chipset page has {fields.Count} '{label}' fields in the chipset entry.");
    }

    // WHY timeouts on every pattern: the page comes from the network.
    [GeneratedRegex(@"<button[^>]*class=""accordion-button[^""]*""[^>]*>(?<os>[^<]*)</button>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SectionHeader();

    [GeneratedRegex(@"<article\b[^>]*driver-download-details[^>]*>.*?</article>", RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Article();

    [GeneratedRegex(@"<h4>(?<name>[^<]*)</h4>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Heading();

    [GeneratedRegex(@"<strong>(?<label>[^<]*)</strong>\s*<p>(?<value>[^<]*)</p>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FieldValue();

    [GeneratedRegex(@"<a\s[^>]*href=""(?<url>[^""]*)""", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Link();
}
