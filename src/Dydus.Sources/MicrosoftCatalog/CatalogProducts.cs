using System.Globalization;
using System.Text.RegularExpressions;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// Maps Microsoft Update Catalog product names ("Windows 11 Client, version 24H2 and later, Servicing Drivers") to the lowest
/// Windows build they cover. WHY a release that is not in the tables is compared with what the running Windows calls itself: the
/// tables end with the Windows of the day this was written, and DYDUŚ has to find drivers for the ones after it without an update
/// of its own. What fits neither way maps to nothing and is not offered: it could mean an unsupported OS.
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

    // WHY 26H1 has a higher build than 26H2: it is a Windows of its own for new hardware (Snapdragon X2), and 26H2 is not an update
    // of it. By the build, "26H1 and later" is not for a PC with 26H2, which is right.
    private static readonly Dictionary<string, int> _windows11 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["21H2"] = 22000,
        ["22H2"] = 22621,
        ["23H2"] = 22631,
        ["24H2"] = 26100,
        ["25H2"] = 26200,
        ["26H2"] = 26300,
        ["26H1"] = 28000,
    };

    private static readonly string[] _oldNames = ["Server", "Windows 10", "Windows 8", "Windows 7", "Windows Vista"];

    /// <summary>"Vibranium" is the 2004 (19041) servicing branch; 20H2-22H2 are updates of it.</summary>
    internal const int VibraniumBuild = 19041;

    /// <summary>The word for it in the catalog's product names.</summary>
    internal const string Vibranium = "Vibranium";

    // Newest first. "Common": what drivers for older hardware are published for. A newer release is not missing here: the running
    // Windows says what it is called, and the catalog says whether anybody publishes for it (see ReleaseWords).
    private static readonly (int Build, string Word, bool Common)[] _releaseWords =
    [
        (26200, "25H2", false), (26100, "24H2", false), (22621, "22H2", true), (22000, "21H2", false),
        (VibraniumBuild, Vibranium, true), (18362, "1903", false), (17763, "1809", false),
    ];

    /// <summary>
    /// The release of <paramref name="platform"/> when it is newer than all of <see cref="ReleaseWords"/>, so that it is worth asking
    /// the catalog whether it has drivers for it (<see cref="DriversFor"/>); else null.
    /// </summary>
    public static string? NewerRelease(TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        return platform.Build > _releaseWords[0].Build && Parse(platform.Release) is not null ? platform.Release : null;
    }

    /// <summary>A search that finds drivers published for <paramref name="release"/> and nothing when there are none (tried 2026-12-25).</summary>
    public static string DriversFor(string release) => $"{release} Servicing Drivers";

    /// <summary>
    /// Words that narrow a search to drivers published for one Windows release, as the catalog's product names spell it: the
    /// newest release that <paramref name="platform"/> has reached, then the common older ones. Empty for a Windows older than
    /// all of them.
    /// </summary>
    /// <param name="newer">The <see cref="NewerRelease"/>, when the catalog has drivers for it.</param>
    public static IReadOnlyList<string> ReleaseWords(TargetPlatform platform, string? newer = null)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var words = _releaseWords.Where(r => r.Build <= platform.Build).Where((r, i) => i == 0 || r.Common).Select(r => r.Word);
        return newer is null ? [.. words] : [newer, .. words];
    }

    /// <summary>
    /// Lowest build covered by any product in the (comma-joined) list that <paramref name="platform"/> may use, or null. For a
    /// release that is not in the tables it is the platform's own build when it has reached that release.
    /// </summary>
    public static int? MinBuild(string products, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(products);
        ArgumentNullException.ThrowIfNull(platform);
        int? min = null;
        foreach (Match m in ProductPattern().Matches(products))
        {
            // "Windows - Client, version 21H2" is how the catalog names the first Windows 11 release.
            int windows = m.Groups["nr"].Success ? int.Parse(m.Groups["nr"].ValueSpan, CultureInfo.InvariantCulture) : 11;
            string release = m.Groups["ver"].Value;
            int? build = windows == 10 && release.Equals(Vibranium, StringComparison.OrdinalIgnoreCase) ? VibraniumBuild : FirstBuild(windows, release, platform);
            if (build is { } b && (min is null || b < min))
            {
                min = b;
            }
        }

        return min;
    }

    /// <summary>
    /// The list names a client Windows, and nothing in it has the form this class reads. Servers and the older names ("Windows 10
    /// Anniversary Update and Later") are written in another way and are none of ours.
    /// </summary>
    public static bool IsUnreadable(string products)
    {
        ArgumentNullException.ThrowIfNull(products);
        return products.Contains(" and later", StringComparison.OrdinalIgnoreCase)
            && !_oldNames.Any(n => products.Contains(n, StringComparison.OrdinalIgnoreCase))
            && !ProductPattern().IsMatch(products);
    }

    /// <summary>
    /// The first build of a Windows release ("22H2"), or null when it is not in the tables and <paramref name="platform"/> has not
    /// reached it.
    /// </summary>
    /// <param name="windows">10, 11, or a later one.</param>
    public static int? FirstBuild(int windows, string release, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentNullException.ThrowIfNull(platform);
        return (windows == 10 ? _windows10 : windows == 11 ? _windows11 : null)?.TryGetValue(release, out int build) == true ? build
            : HasReached(windows, release, platform) ? platform.Build
            : null;
    }

    /// <summary>
    /// By name: "27H2" is reached by 27H2 and 28H2. WHY a first half of a year only by itself: 26H1 was a Windows for certain new
    /// hardware, which the next release was no update of. WHY Windows 10 never: it has no releases after the ones in its table.
    /// </summary>
    private static bool HasReached(int windows, string release, TargetPlatform platform) =>
        windows is >= 11 && windows <= platform.WindowsNumber
        && Parse(release) is { } wanted && Parse(platform.Release) is { } own
        && (wanted.Half == 1 ? wanted == own : wanted.CompareTo(own) <= 0);

    private static (int Year, int Half)? Parse(string? release) =>
        release is { Length: 4 } && char.IsAsciiDigit(release[0]) && char.IsAsciiDigit(release[1]) && release[2] is 'H' or 'h' && char.IsAsciiDigit(release[3])
            ? (((release[0] - '0') * 10) + release[1] - '0', release[3] - '0')
            : null;

    [GeneratedRegex(
        @"Windows (?:(?<nr>10)|(?<nr>\d\d) Client|- Client)(?: S)?,\s+(?:version\s+(?<ver>\w+)|(?<ver>Vibranium))\s+and later",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProductPattern();
}
