using System.Text.RegularExpressions;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// Maps Microsoft Update Catalog product names ("Windows 11 Client, version 24H2 and later, Servicing Drivers")
/// to the lowest Windows build they cover. A product that isn't recognized maps to nothing, and a candidate
/// with no recognized product is never offered: an unknown product could mean an unsupported OS.
/// </summary>
internal static partial class CatalogProducts
{
    private static readonly Dictionary<string, int> _windows10 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["1507"] = 10240,
        ["1511"] = 10586,
        ["1607"] = 14393,
        ["1703"] = 15063,
        ["1709"] = 16299,
        ["1803"] = 17134,
        ["1809"] = 17763,
        ["1903"] = 18362,
        ["1909"] = 18363,
        ["2004"] = 19041,
        ["20H2"] = 19042,
        ["21H1"] = 19043,
        ["21H2"] = 19044,
        ["22H2"] = 19045,
    };

    // WHY no 26H1: it is a separate Windows 11 platform release (build 28000) for new hardware only, so
    // "26H1 and later" doesn't follow build order. Unknown means dropped, which is the safe side.
    private static readonly Dictionary<string, int> _windows11 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["21H2"] = 22000,
        ["22H2"] = 22621,
        ["23H2"] = 22631,
        ["24H2"] = 26100,
        ["25H2"] = 26200,
        ["26H2"] = 26300,
    };

    /// <summary>"Vibranium" is the 2004 (19041) servicing branch; 20H2-22H2 are updates of it.</summary>
    internal const int VibraniumBuild = 19041;

    /// <summary>The word for it in the catalog's product names.</summary>
    internal const string Vibranium = "Vibranium";

    // Newest first. "Common": what drivers for older hardware are published for. WHY no 26H2 here: no maker publishes for it
    // yet (asked for 12 devices, 2026-12-23), and the word would find nothing while "25H2 and later" has what fits.
    private static readonly (int Build, string Word, bool Common)[] _releaseWords =
    [
        (26200, "25H2", false), (26100, "24H2", false), (22621, "22H2", true), (22000, "21H2", false),
        (VibraniumBuild, Vibranium, true), (18362, "1903", false), (17763, "1809", false),
    ];

    /// <summary>
    /// Words that narrow a search to drivers published for one Windows release, as the catalog's product names spell it: the
    /// newest release that <paramref name="build"/> has reached, then the common older ones. Empty for a Windows older than
    /// all of them.
    /// </summary>
    public static IReadOnlyList<string> ReleaseWords(int build) =>
        [.. _releaseWords.Where(r => r.Build <= build).Where((r, i) => i == 0 || r.Common).Select(r => r.Word)];

    /// <summary>Lowest build covered by any recognized product in the (comma-joined) product list, or null.</summary>
    public static int? MinBuild(string products)
    {
        ArgumentNullException.ThrowIfNull(products);
        int? min = null;
        foreach (Match m in ProductPattern().Matches(products))
        {
            int? build = Map(m.Groups["os"].Value, m.Groups["ver"].Value);
            if (build is { } b && (min is null || b < min))
            {
                min = b;
            }
        }

        return min;
    }

    /// <summary>
    /// The first build of a Windows release ("22H2"). One this list doesn't know is newer than all it knows, so a driver for it alone
    /// is only for a PC with a newer Windows too.
    /// </summary>
    public static int FirstBuild(bool windows11, string release)
    {
        var table = windows11 ? _windows11 : _windows10;
        return table.TryGetValue(release, out int build) ? build : table.Values.Max() + 1;
    }

    private static int? Map(string os, string version)
    {
        if (version.Equals(Vibranium, StringComparison.OrdinalIgnoreCase))
        {
            return os.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase) ? VibraniumBuild : null;
        }

        // "Windows - Client, version 21H2" is how the catalog names the first Windows 11 release.
        var table = os.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase) ? _windows10 : _windows11;
        return table.TryGetValue(version, out int build) ? build : null;
    }

    [GeneratedRegex(
        @"(?<os>Windows 11 Client(?: S)?|Windows - Client(?: S)?|Windows 10(?: S)?),\s+(?:version\s+(?<ver>\w+)|(?<ver>Vibranium))\s+and later",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProductPattern();
}
