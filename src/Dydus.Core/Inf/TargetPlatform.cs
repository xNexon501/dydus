using System.Globalization;
using Dydus.Core.Hardware;

namespace Dydus.Core.Inf;

/// <summary>The OS a driver must fit, in the terms INF TargetOSVersion decorations use.</summary>
/// <param name="Architecture">INF architecture name: <c>amd64</c>, <c>arm64</c>, <c>x86</c>, <c>arm</c>.</param>
/// <param name="ProductType">1 = workstation (VER_NT_WORKSTATION), 3 = server.</param>
public sealed record TargetPlatform(string Architecture, int MajorVersion, int MinorVersion, int Build, int ProductType = 1)
{
    public const int Workstation = 1;

    /// <summary>What this Windows calls its release, e.g. "25H2". Null when it is not known.</summary>
    public string? Release { get; init; }

    /// <summary>10, 11, or a later one (<see cref="WindowsVersion.Number"/>).</summary>
    public int WindowsNumber { get; init; } = WindowsVersion.Number(Build, productName: null);

    /// <summary>
    /// Null when the architecture is unknown. Product type is assumed to be workstation: DYDUŚ targets
    /// Windows 10/11 client editions.
    /// </summary>
    public static TargetPlatform? FromSystemInfo(SystemInfo system)
    {
        ArgumentNullException.ThrowIfNull(system);
        string? arch = InfArchitecture(system.Architecture);
        if (arch is null)
        {
            return null;
        }

        string[] parts = system.OsVersion.Split('.');
        int major = parts.Length > 0 && int.TryParse(parts[0], CultureInfo.InvariantCulture, out int ma) ? ma : 10;
        int minor = parts.Length > 1 && int.TryParse(parts[1], CultureInfo.InvariantCulture, out int mi) ? mi : 0;
        return new TargetPlatform(arch, major, minor, system.OsBuild, Workstation)
        {
            Release = system.OsDisplayVersion,
            WindowsNumber = WindowsVersion.Number(system.OsBuild, system.OsProductName),
        };
    }

    /// <summary>Maps <see cref="System.Runtime.InteropServices.Architecture"/> names (as stored in dumps) to INF names.</summary>
    public static string? InfArchitecture(string? architecture) => architecture?.ToUpperInvariant() switch
    {
        "X64" => "amd64",
        "ARM64" => "arm64",
        "X86" => "x86",
        "ARM" => "arm",
        _ => null,
    };
}
