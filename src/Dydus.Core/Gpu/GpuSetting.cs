namespace Dydus.Core.Gpu;

/// <summary>Where a <see cref="GpuSetting"/> is stored.</summary>
public enum GpuSettingPlace
{
    /// <summary>A key under <c>HKEY_LOCAL_MACHINE</c>, one for the whole PC.</summary>
    Machine,

    /// <summary>A key below the driver key of the card's HDMI audio device.</summary>
    AudioDriver,

    /// <summary>NVIDIA's own tool in the installed driver reads and writes it: 1 is on, 0 is off.</summary>
    NvidiaTool,
}

/// <param name="Binary">Stored as four bytes (<c>REG_BINARY</c>), not as a number (<c>REG_DWORD</c>).</param>
/// <param name="Value">What the option sets.</param>
public sealed record GpuSettingValue(string Name, bool Binary, uint Value);

/// <summary>
/// An option that is a few values, written after the driver is in. WHY after and not into the package: a changed
/// INF no longer matches its signed catalog. WHY the place comes from here and never from the history file: an undo writes
/// with admin rights, and only to the values an option owns.
/// </summary>
public sealed record GpuSetting(GpuOption Option, GpuSettingPlace Place, string Key, IReadOnlyList<GpuSettingValue> Values)
{
    private static readonly IReadOnlyList<GpuSetting> _all =
    [
        // Microsoft Learn, "Audio Device Class Inactivity Timer Implementation": the idle times are in seconds and 0 turns
        // the timer off. The vendors' INFs write them as four bytes (NVIDIA 4 s, AMD 10 s).
        new(GpuOption.AudioSleepOff, GpuSettingPlace.AudioDriver, "PowerSettings", [new("ConservationIdleTime", true, 0), new("PerformanceIdleTime", true, 0)]),

        new(GpuOption.AnselOff, GpuSettingPlace.NvidiaTool, @"NvCamera\NvCameraEnable.exe", [new("Ansel", false, 0)]),

        // Not documented by Microsoft; NVIDIA's support article 5157 offers it against flicker and black screens.
        new(GpuOption.OverlaysOff, GpuSettingPlace.Machine, @"SOFTWARE\Microsoft\Windows\Dwm", [new("OverlayTestMode", false, 5)]),

        // NVIDIA's DLSS programming guide: 0x400 shows the indicator, 0 or no value hides it.
        new(GpuOption.DlssIndicator, GpuSettingPlace.Machine, @"SOFTWARE\NVIDIA Corporation\Global\NGXCore", [new("ShowDlssIndicator", false, 0x400)]),
    ];

    /// <summary>
    /// Works only after Windows was restarted: the window manager reads its overlay mode when it starts. The audio driver
    /// reads its idle times when its device starts, DLSS its value at each start of a game.
    /// </summary>
    public bool NeedsWindowsRestart => Option == GpuOption.OverlaysOff;

    /// <summary>Null for an option that is a part of the install, not a setting.</summary>
    public static GpuSetting? Of(GpuOption option) => _all.FirstOrDefault(s => s.Option == option);
}
