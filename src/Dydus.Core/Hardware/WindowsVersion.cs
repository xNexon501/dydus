using System.Globalization;
using System.Text.RegularExpressions;

namespace Dydus.Core.Hardware;

public static partial class WindowsVersion
{
    /// <summary>First Windows 11 build (21H2).</summary>
    public const int FirstWindows11Build = 22000;

    /// <summary>
    /// The number in the name: 10, 11, or a later one. WHY the build number: the registry <c>ProductName</c> still says
    /// "Windows 10" on Windows 11, and the major version is 10 on both. WHY that name all the same when it says more than the
    /// build does: it is the only place where a Windows that did not exist when this was written can say what it is called.
    /// </summary>
    public static int Number(int build, string? productName)
    {
        int byBuild = build >= FirstWindows11Build ? 11 : 10;
        return productName is not null && ProductNumber().Match(productName) is { Success: true } m
            ? Math.Max(byBuild, int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture))
            : byBuild;
    }

    /// <summary>"Windows 11", see <see cref="Number"/>.</summary>
    public static string Name(int build, string? productName) =>
        string.Create(CultureInfo.InvariantCulture, $"Windows {Number(build, productName)}");

    // WHY two digits only: "Windows Server 2025" and the like are no client Windows.
    [GeneratedRegex(@"^Windows (\d{2})\b", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProductNumber();
}
