namespace Dydus.Core.Gpu;

/// <summary>
/// A part of AMD's display package with an INF and a signed catalog of its own, which the driver works without. WHY it can
/// be left out: the display INF only names it in a <c>CopyINF</c> line, and Windows skips a name that has no file, so no
/// signed file is changed.
/// </summary>
/// <param name="InfName">The part's INF; its folder in the package has the same name without the extension.</param>
/// <param name="HardwareId">The hardware ID of the device the part makes.</param>
/// <param name="Service">
/// The service whose start type 4 (disabled) means the part is off although it is installed, or null when the part has
/// none. WHY this one of the INF's services: it is the one that runs (Crash Defender's user mode service, the controller's
/// function driver); the other tools disable that one.
/// </param>
public sealed record AmdPart(GpuOption Option, string InfName, string HardwareId, string? Service)
{
    public static IReadOnlyList<AmdPart> All { get; } =
    [
        new(GpuOption.CrashDefenderOff, "amdfendr.inf", @"ROOT\AMDLOG", "AMD Crash Defender Service"),
        new(GpuOption.ControllerEmulationOff, "amdxe.inf", @"ROOT\AMDXE", "AMDXE"),
        new(GpuOption.NoiseSuppressionOff, "amdfdans.inf", @"SWC\AMDFDANS-1.0.0", null),
    ];

    /// <summary>Null for an option that leaves no part out.</summary>
    public static AmdPart? Of(GpuOption option) => All.FirstOrDefault(p => p.Option == option);

    /// <summary>The part's INF among the files of an unpacked package, or null when this release has no such part.</summary>
    public string? FindInf(IEnumerable<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);

        // WHY only in its own folder: everything in that folder is taken away with it.
        string end = $@"\{Path.GetFileNameWithoutExtension(InfName)}\{InfName}";
        return files.FirstOrDefault(f => f.Replace('/', '\\').EndsWith(end, StringComparison.OrdinalIgnoreCase));
    }
}
