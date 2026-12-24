using System.Globalization;
using System.Text.RegularExpressions;

namespace Dydus.Core;

/// <summary>
/// Short dates with every digit: 01.12.2027 and not 1.12.2027. WHY: in a list of dates they are then all of one width and are
/// read at a glance. The order and the separators stay those of the user's region.
/// </summary>
public static partial class FullDates
{
    /// <summary>Makes every short date of this app look like that. WHY in the culture: no screen can forget it.</summary>
    public static void Use()
    {
        var culture = (CultureInfo)CultureInfo.CurrentCulture.Clone();
        culture.DateTimeFormat.ShortDatePattern = Pattern(culture.DateTimeFormat.ShortDatePattern);
        CultureInfo.CurrentCulture = culture;
        CultureInfo.DefaultThreadCurrentCulture = culture;
    }

    /// <summary>The pattern with two digits for day and month and four for the year. A month's name and quoted text stay.</summary>
    internal static string Pattern(string shortDate)
    {
        ArgumentNullException.ThrowIfNull(shortDate);
        return Part().Replace(shortDate, m => m.Value switch
        {
            "d" => "dd",
            "M" => "MM",
            "y" or "yy" => "yyyy",
            _ => m.Value,
        });
    }

    [GeneratedRegex(@"'[^']*'|""[^""]*""|\\.|d+|M+|y+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Part();
}
