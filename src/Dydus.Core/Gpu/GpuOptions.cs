namespace Dydus.Core.Gpu;

/// <summary>
/// One choice under "Advanced options" of a graphics card. All are off by default: the plain install is the display driver
/// and the HDMI audio driver as their maker ships them. The names are stored in the settings and the history files.
/// </summary>
public enum GpuOption
{
    /// <summary>NVIDIA: PhysX goes in with the driver.</summary>
    PhysX,

    /// <summary>AMD: the app with the card's settings goes in with the driver, or alone from the package of the installed driver.</summary>
    AmdSoftware,

    /// <summary>The card's HDMI audio device no longer sleeps after a few seconds of silence.</summary>
    AudioSleepOff,

    /// <summary>NVIDIA: pictures and filters in games.</summary>
    AnselOff,

    /// <summary>AMD: the service that saves data after a driver crash.</summary>
    CrashDefenderOff,

    /// <summary>AMD: the virtual controller for AMD Link.</summary>
    ControllerEmulationOff,

    /// <summary>AMD: cleans up the microphone's sound.</summary>
    NoiseSuppressionOff,

    /// <summary>AMD: the report window that opens after a driver crash. Only AMD's full installer brings it.</summary>
    BugReportToolOff,

    /// <summary>Multiplane overlays, for every card in the PC.</summary>
    OverlaysOff,

    /// <summary>NVIDIA: a text in the corner of a game that names its DLSS version.</summary>
    DlssIndicator,
}

public static class GpuOptions
{
    /// <summary>The options for a vendor's cards, in the order they are shown. None for Intel: its driver comes from the catalog as it is.</summary>
    public static IReadOnlyList<GpuOption> For(GpuVendor vendor) => vendor switch
    {
        GpuVendor.Nvidia => [GpuOption.PhysX, GpuOption.AudioSleepOff, GpuOption.AnselOff, GpuOption.OverlaysOff, GpuOption.DlssIndicator],
        GpuVendor.Amd => [GpuOption.AmdSoftware, GpuOption.AudioSleepOff, GpuOption.CrashDefenderOff, GpuOption.ControllerEmulationOff, GpuOption.NoiseSuppressionOff, GpuOption.BugReportToolOff, GpuOption.OverlaysOff],
        _ => [],
    };

    /// <summary>The chosen options that exist for <paramref name="vendor"/>'s cards, each once, in the order of <see cref="For"/>.</summary>
    public static IReadOnlyList<GpuOption> Chosen(GpuVendor vendor, IEnumerable<GpuOption>? saved)
    {
        var chosen = (saved ?? []).ToHashSet();
        return [.. For(vendor).Where(chosen.Contains)];
    }

    /// <summary>The option as the logs and the command line name it: what it does, with its verb.</summary>
    public static string Name(GpuOption option) => option switch
    {
        GpuOption.PhysX => "Install PhysX",
        GpuOption.AmdSoftware => "Install AMD Software",
        GpuOption.AudioSleepOff => "Disable HDMI audio sleep",
        GpuOption.AnselOff => "Disable Ansel",
        GpuOption.CrashDefenderOff => "Disable AMD Crash Defender",
        GpuOption.ControllerEmulationOff => "Disable controller emulation",
        GpuOption.NoiseSuppressionOff => "Disable noise suppression",
        GpuOption.BugReportToolOff => "Disable AMD Bug Report Tool",
        GpuOption.OverlaysOff => "Disable MPO overlays",
        GpuOption.DlssIndicator => "Show the DLSS indicator",
        _ => option.ToString(),
    };
}
