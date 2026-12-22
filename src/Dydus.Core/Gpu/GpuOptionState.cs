namespace Dydus.Core.Gpu;

/// <summary>What Windows has now for an option, whoever changed it.</summary>
public enum GpuOptionState
{
    /// <summary>As the driver's maker ships it: the tick is empty.</summary>
    Off,

    /// <summary>Exactly as the option sets it: the tick is set.</summary>
    On,

    /// <summary>Changed, but not to the option's value (another value, or another program's way). Never overwritten silently.</summary>
    Other,

    /// <summary>Can't be read now: the tick shows the saved choice.</summary>
    Unknown,
}

/// <summary>Why a state needs a short note next to its tick.</summary>
public enum GpuOptionStateNote
{
    None,

    /// <summary>A value the option doesn't set (MPO 3, the DLSS indicator for debug DLLs only).</summary>
    OtherValue,

    /// <summary>MPO is off through <c>DisableOverlays</c>, another program's value that DYDUŚ never writes.</summary>
    OverlaysDisabledOtherWay,

    /// <summary>An AMD part is installed, but its service was disabled (Radeon Software Slimmer does it so).</summary>
    ServiceDisabled,

    /// <summary>PhysX or AMD Software is installed. Who brought PhysX is not known: Windows only lists it as a program.</summary>
    Installed,

    /// <summary>AMD's own setup installed AMD Software, with recording and the rest. DYDUŚ leaves it alone, so the tick can't be changed.</summary>
    MakersSetup,

    /// <summary>The card has no HDMI audio device.</summary>
    NoAudioDevice,

    /// <summary>A value has an unexpected form, NVIDIA's tool is missing or failed, or the driver store could not be read.</summary>
    CannotRead,
}

/// <param name="ByDydus">DYDUŚ made the change that is in effect now. False for <see cref="GpuOptionState.On"/> means "already disabled outside DYDUŚ".</param>
public sealed record GpuOptionStatus(GpuOption Option, GpuOptionState State, bool ByDydus, GpuOptionStateNote Note = GpuOptionStateNote.None);
