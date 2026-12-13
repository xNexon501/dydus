using Dydus.Core.Drivers;

namespace Dydus.Core.Gpu;

/// <summary>
/// AMD's internal build string, e.g. <c>25.10.45.29-261112a-206089C-AMD-Software-Adrenalin-Edition</c>. AMD's driver
/// manifests give it per package, and the AMD driver writes the same string as <c>ReleaseVersion</c> into the
/// display adapter's driver key (seen on an RX 6800 XT with Adrenalin 26.11.2, 2026-11-29). The marketing version
/// (<c>26.11.2</c>) is the same on several driver branches, so only the internal build tells two packages apart.
/// </summary>
public static class AmdRelease
{
    /// <summary>The four numbers before the first dash, as a version. Null when they aren't there.</summary>
    public static DriverVersion? BuildVersion(string? internalBuild)
    {
        if (string.IsNullOrWhiteSpace(internalBuild))
        {
            return null;
        }

        string head = internalBuild.Trim();
        int dash = head.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            head = head[..dash];
        }

        return head.Split('.').Length == 4 && DriverVersion.TryParse(head, out var version) ? version : null;
    }

    /// <summary>
    /// The marketing version from the driver key's <c>RadeonSoftwareVersion</c>, e.g. <c>26.11.2</c>. Null when the text
    /// is no such version. Only to show: it can't tell two packages apart (see above).
    /// </summary>
    public static string? MarketingVersion(string? radeonSoftwareVersion)
    {
        string text = radeonSoftwareVersion?.Trim() ?? "";
        return text.Contains('.', StringComparison.Ordinal) && DriverVersion.TryParse(text, out _) ? text : null;
    }

    /// <summary>
    /// The marketing version with the build behind it, e.g. <c>26.11.2 (25.10.45.29)</c>, to tell two packages of one
    /// marketing version apart. The version alone when the build isn't readable.
    /// </summary>
    public static string WithBuild(string version, string? internalBuild) =>
        BuildVersion(internalBuild) is { } build ? $"{version} ({build})" : version;
}
