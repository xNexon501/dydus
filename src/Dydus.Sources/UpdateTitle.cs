using System.Text.RegularExpressions;
using Dydus.Core.Drivers;

namespace Dydus.Sources;

/// <summary>
/// Reads the driver version from a Microsoft update title. Windows Update Agent has no version property
/// (checked 2026-11-29), and older Microsoft Update Catalog entries show "n/a" in their version field, but
/// the titles of both end with the version in one of two forms:
/// "Intel Corporation - Bluetooth - 22.30.0.4" or "Intel net Driver Update (24.30.1.1)".
/// </summary>
internal static partial class UpdateTitle
{
    /// <summary>Null when the title doesn't end with a version.</summary>
    public static DriverVersion? Version(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        try
        {
            var m = TitleVersion().Match(title);
            return m.Success ? DriverVersion.ParseOrNull(m.Groups["v"].Value) : null;
        }
        catch (RegexMatchTimeoutException)
        {
            // Treated like a title without a version: the entry is skipped, the check goes on.
            return null;
        }
    }

    /// <summary>
    /// True when the title names an extension: an add-on Windows puts on top of a device's driver, never the driver
    /// itself ("Huawei Device Co., Ltd. - Extension - 27.0.2.20", "SteelSeries ApS Extension Driver Update (1.0.19.0)").
    /// WHY from the title: neither source has a field for it, the catalog's class says "Other Hardware" (2026-12-22).
    /// </summary>
    public static bool IsExtension(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        try
        {
            return TitleExtension().IsMatch(title);
        }
        catch (RegexMatchTimeoutException)
        {
            // The package's own INF is checked again before an install.
            return false;
        }
    }

    [GeneratedRegex(@"\s-\s+Extension\s+-\s|\sExtension\s+Driver\s+Update\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TitleExtension();

    [GeneratedRegex("""(?:\s-\s|\()(?<v>\d+(?:\.\d+){1,3})\)?\s*$""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex TitleVersion();
}
