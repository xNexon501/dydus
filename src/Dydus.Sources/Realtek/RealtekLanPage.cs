using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Dydus.Core.Drivers;
using Dydus.Sources.Gpu;

namespace Dydus.Sources.Realtek;

/// <summary>
/// Realtek's download page for its PCIe Ethernet controllers, read for the Windows 10/11 driver packages it lists.
/// Read only for a note: every download on realtek.com goes through a captcha page, so DYDUŚ never fetches a file
/// from there and only tells the user a newer driver exists.
/// </summary>
public static partial class RealtekLanPage
{
    public const string SourceName = "Realtek LAN driver page";

    /// <summary>The page the user is pointed to, and the only one read.</summary>
    public static readonly Uri PageUri = new("https://www.realtek.com/Download/List?cate_id=584");

    public static readonly IReadOnlySet<string> Hosts = new HashSet<string>(["www.realtek.com"], StringComparer.OrdinalIgnoreCase);

    /// <summary>WHY 2 MiB: the page was 134 KB on 2026-12-09.</summary>
    public const int MaxPageBytes = 2 << 20;

    /// <summary>The rows read, by their exact description. WHY exact: the same table also lists DASH and
    /// diagnostic tools and server builds, which are not the driver a PC normally runs.</summary>
    private static readonly (string Description, RealtekLanFamily Family, bool PowerSaving)[] _rows =
    [
        ("Win10/Win11 Auto Installation Program (NDIS)", RealtekLanFamily.Ndis, true),
        ("Win11 Auto Installation Program (NetAdapterCx)", RealtekLanFamily.NetAdapterCx, true),
        ("Win10/Win11 Auto Installation Program (NDIS) - Not Support Power Saving", RealtekLanFamily.Ndis, false),
        ("Win11 Auto Installation Program (NetAdapterCx) - Not Support Power Saving", RealtekLanFamily.NetAdapterCx, false),
    ];

    /// <summary>The row's description on the page, so the user can find it there.</summary>
    public static string RowName(RealtekLanRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return _rows.Single(r => r.Family == release.Family && r.PowerSaving == release.PowerSaving).Description;
    }

    /// <exception cref="SourceException">The page could not be fetched or no longer has the expected layout.</exception>
    public static Task<IReadOnlyList<RealtekLanRelease>> FetchAsync(Action<string>? log, CancellationToken ct) =>
        FetchAsync(handler: null, ResponseCache.Default("realtek"), log, ct);

    /// <param name="cache">
    /// Keeps the page for a day. WHY: with the catalog's answers kept too, this one page was what the results waited for (0.6 of 1 s).
    /// WHY on the disk, where any program of the user can change it: only a version and a date are read from it, for a note.
    /// </param>
    internal static async Task<IReadOnlyList<RealtekLanRelease>> FetchAsync(HttpMessageHandler? handler, ResponseCache? cache, Action<string>? log, CancellationToken ct)
    {
        string key = PageUri.AbsoluteUri;
        if (cache is not null && cache.TryGet(key, out string kept))
        {
            try
            {
                return Parse(kept);
            }
            catch (SourceException)
            {
                // Not a page this version can read: asked for again.
            }
        }

        using var client = new VendorHttpClient("Realtek", Hosts, MaxPageBytes, handler, log: log);
        var (releases, page) = await client.GetAsync(PageUri, html => (Parse(html), html), ct).ConfigureAwait(false);
        cache?.Set(key, page);
        return releases;
    }

    /// <summary>
    /// The NDIS and the NetAdapterCx package from the page's Windows table: each row exactly once, with a version of
    /// its family's shape and a date. A row without power saving that is not like that is left out. WHY: few PCs need it, and the
    /// others must not lose their note because of it. Anything else is a layout change DYDUŚ doesn't guess around.
    /// </summary>
    /// <exception cref="SourceException">The Windows table or a row is missing, appears twice, or a field is unexpected.</exception>
    public static IReadOnlyList<RealtekLanRelease> Parse(string html)
    {
        ArgumentNullException.ThrowIfNull(html);
        if (html.Length > MaxPageBytes)
        {
            throw new SourceException($"Realtek's LAN driver page is larger than {MaxPageBytes} bytes.");
        }

        var headers = SectionTitle().Matches(html);
        var windows = headers.Where(h => WebUtility.HtmlDecode(h.Groups["title"].Value).Trim() == "Windows").ToList();
        if (windows.Count != 1)
        {
            throw new SourceException($"Realtek's LAN driver page has {windows.Count} Windows sections.");
        }

        int start = windows[0].Index + windows[0].Length;
        int end = headers.FirstOrDefault(h => h.Index > start) is { } next ? next.Index : html.Length;
        var rows = Row().Matches(html[start..end])
            .Select(r => Cell().Matches(r.Value).Select(c => WebUtility.HtmlDecode(c.Groups["text"].Value).Trim()).ToList())
            .ToList();

        var releases = new List<RealtekLanRelease>();
        foreach (var (description, family, powerSaving) in _rows)
        {
            try
            {
                releases.Add(ReadRow(rows, description, family, powerSaving));
            }
            catch (SourceException) when (!powerSaving)
            {
                // Left out, see above.
            }
        }

        return releases;
    }

    private static RealtekLanRelease ReadRow(List<List<string>> rows, string description, RealtekLanFamily family, bool powerSaving)
    {
        var found = rows.Where(cells => cells.Count > 0 && cells[0] == description).ToList();
        if (found.Count != 1)
        {
            throw new SourceException($"Realtek's LAN driver page lists '{description}' {found.Count} times.");
        }

        // Cells after the download cell: description, version, date, size.
        var cells = found[0];
        if (cells.Count != 4)
        {
            throw new SourceException($"Realtek's LAN driver page has {cells.Count} text fields for '{description}', not 4.");
        }

        var match = (family == RealtekLanFamily.Ndis ? NdisVersion() : NetAdapterCxVersion()).Match(cells[1]);
        if (!match.Success || !int.TryParse(match.Groups["line"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int line))
        {
            throw new SourceException($"Realtek's LAN driver page gives an unexpected version for '{description}': '{cells[1]}'.");
        }

        if (!DateOnly.TryParseExact(cells[2], "yyyy/MM/dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new SourceException($"Realtek's LAN driver page gives an unexpected date for '{description}': '{cells[2]}'.");
        }

        return new RealtekLanRelease(family, cells[1], line, date, powerSaving);
    }

    // WHY timeouts on every pattern: the page comes from the network.
    [GeneratedRegex(@"<h2 class=""title"">(?<title>[^<]*)</h2>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SectionTitle();

    [GeneratedRegex(@"<tr>.*?</tr>", RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Row();

    /// <summary>Plain text cells only: the download cell has a class and holds the links.</summary>
    [GeneratedRegex(@"<td>(?<text>[^<]*)</td>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Cell();

    /// <summary>NDIS packages are <c>10.NN.x</c>, e.g. 10.80.50.</summary>
    [GeneratedRegex(@"^10\.(?<line>\d{1,3})\.\d{1,3}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NdisVersion();

    /// <summary>NetAdapterCx packages are <c>11.0NN.x</c>, e.g. 11.031.50.</summary>
    [GeneratedRegex(@"^11\.(?<line>\d{3})\.\d{1,3}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NetAdapterCxVersion();
}
