namespace Dydus.Core.Gpu;

/// <summary>
/// The version of Microsoft's Visual C++ runtime as Windows' registry names it. WHY the check at all: Microsoft's page
/// "Redistribute Visual C++ files" asks installers to skip the package when a newer one is there, as it would end with an error.
/// </summary>
public static class VisualCppVersion
{
    /// <summary>Whether the runtime of a package has to be installed. Versions 14 replace each other, so only an older one counts as missing.</summary>
    /// <param name="installed">Null when there is none.</param>
    public static bool IsNeeded(Version? installed, Version package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return installed is null || ThreeParts(installed) < ThreeParts(package);
    }

    /// <summary>"v14.38.33135.00" from the registry or "14.38.33135.0" from the file; null for anything else.</summary>
    public static Version? Parse(string? text) => Version.TryParse(text?.Trim().TrimStart('v', 'V'), out var version) ? version : null;

    /// <summary>WHY without the fourth: the registry writes it as "00", other places leave it out.</summary>
    private static Version ThreeParts(Version version) => new(version.Major, version.Minor, Math.Max(version.Build, 0));
}
