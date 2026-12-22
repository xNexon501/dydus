using Dydus.Core.Inf;

namespace Dydus.Core.Gpu;

/// <summary>
/// What DYDUŚ takes from an AMD Software (Adrenalin) installer: the display driver and the card's HDMI/DP audio
/// driver, installed as INF packages the Windows PnP way. AMD's own setup and its apps are never run. Folder names
/// as in the 26.11.2 package (display INF in <c>Packages\Drivers\Display\WT6A_INF</c>, audio in
/// <c>Packages\Drivers\Audio\hdmi\wt64a</c>); the display folder is taken whole so a renamed subfolder still works.
/// </summary>
public static class AmdDriverPackage
{
    public const string DisplayFolder = "Packages/Drivers/Display";

    public const string AudioFolder = "Packages/Drivers/Audio/hdmi";

    /// <summary>Archive folders to extract from the installer.</summary>
    public static IReadOnlyList<string> Folders { get; } = [DisplayFolder, AudioFolder];

    /// <summary>
    /// The files of the installer that bring a part back: the parts' own folders, and the INFs, which name the release. WHY not
    /// the display folder whole: in 26.12.1 it unpacks to 2.2 GB, these files to 66 MB.
    /// </summary>
    /// <param name="path">The file's path in the archive, with <c>/</c>.</param>
    public static bool IsForParts(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.StartsWith(DisplayFolder + "/", StringComparison.OrdinalIgnoreCase)
            && (path.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)
                || AmdPart.All.Any(p => path.Contains($"/{Path.GetFileNameWithoutExtension(p.InfName)}/", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// Null when the display INF writes exactly the offered internal build as <c>ReleaseVersion</c> into the driver
    /// key; otherwise why not. WHY: the installer's file version only names the marketing release (26.11.2), which
    /// several driver branches share; the INF is covered by the WHQL catalog, so this ties the signed driver to the
    /// release the user was shown. It is also the value the update check reads afterwards, so an install that passed
    /// this check shows as up to date.
    /// </summary>
    public static string? ReleaseMismatch(InfFile inf, string? internalBuild)
    {
        ArgumentNullException.ThrowIfNull(inf);
        if (string.IsNullOrWhiteSpace(internalBuild))
        {
            return "the offer names no internal build to compare the driver with";
        }

        // AddReg entries are "HKR, subkey, value name, flags, data"; the INF has no key before an "=".
        var values = inf.AllLines
            .Where(l => l.Key is null
                && string.Equals(l.Value(0)?.Trim(), "HKR", StringComparison.OrdinalIgnoreCase)
                && l.Value(1) is null
                && string.Equals(l.Value(2)?.Trim(), "ReleaseVersion", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.Value(4) is { } data ? inf.Expand(data).Trim() : "")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return values.Count switch
        {
            0 => "the display driver names no AMD release",
            1 when string.Equals(values[0], internalBuild.Trim(), StringComparison.OrdinalIgnoreCase) => null,
            1 => $"the display driver is release {values[0]}, not the offered {internalBuild.Trim()}",
            _ => $"the display driver names {values.Count} different AMD releases",
        };
    }
}
