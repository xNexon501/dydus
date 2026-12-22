using Dydus.Core.Inf;

namespace Dydus.Core.Gpu;

/// <summary>
/// What DYDUŚ takes from an AMD Software (Adrenalin) installer: the display driver and the card's HDMI/DP audio
/// driver, installed as INF packages the Windows PnP way, and on request AMD Software, the app. AMD's own setup is never run. Folder names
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
    /// The installer of AMD Software in AMD's package. It is never run: it would bring recording and the VR add-on too. Seen in
    /// 26.12.1 as <c>Packages\Drivers\Display\WT6A_INF\B026884\ccc2_install.exe</c>; the number belongs to the release.
    /// </summary>
    public const string AppInstallerName = "ccc2_install.exe";

    /// <summary>What all versions of AMD Software's own MSI share (<c>UpgradeCode</c>; the MSI calls itself "AMD Settings").</summary>
    public const string AppUpgradeCode = "{A837E2B7-5BA6-4286-BC21-A002FCDD9A85}";

    /// <param name="path">The file's path in the archive, with <c>/</c>.</param>
    public static bool IsAppInstaller(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.StartsWith(DisplayFolder + "/", StringComparison.OrdinalIgnoreCase) && path.EndsWith("/" + AppInstallerName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Null when an MSI's properties say that it is AMD Software for the release <paramref name="internalBuild"/>; otherwise why
    /// not. WHY the release too: AMD builds the app with the driver, and one next to another driver is not tested by anybody.
    /// </summary>
    /// <param name="properties">The MSI's <c>Property</c> table.</param>
    /// <param name="internalBuild">The release's internal build, e.g. "25.10.45.35-261204a-206915C-AMD-Software-Adrenalin-Edition"; the app names its first part.</param>
    public static string? AppMismatch(IReadOnlyDictionary<string, string> properties, string? internalBuild)
    {
        ArgumentNullException.ThrowIfNull(properties);
        if (!string.Equals(properties.GetValueOrDefault("UpgradeCode"), AppUpgradeCode, StringComparison.OrdinalIgnoreCase))
        {
            return "it is not AMD Software";
        }

        string build = internalBuild?.Trim().Split('-')[0] ?? "";
        string? app = properties.GetValueOrDefault("CNVersion")?.Trim();
        return build.Length > 0 && string.Equals(app, build, StringComparison.Ordinal) ? null : $"AMD Software is for release {app ?? "?"}, not for {(build.Length > 0 ? build : "?")}";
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
