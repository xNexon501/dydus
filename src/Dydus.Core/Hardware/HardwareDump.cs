using Dydus.Core.Gpu;

namespace Dydus.Core.Hardware;

/// <summary>Everything one scan found. Written by <c>dydus export-dump</c>.</summary>
public sealed record HardwareDump
{
    /// <summary>Bump when the JSON shape changes incompatibly.</summary>
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public required DateTimeOffset CreatedUtc { get; init; }

    /// <summary>DYDUŚ version that produced the dump.</summary>
    public required string ToolVersion { get; init; }

    /// <summary>True when <see cref="DumpAnonymizer"/> was applied.</summary>
    public bool Anonymized { get; init; }

    public required SystemInfo System { get; init; }

    public required IReadOnlyList<Device> Devices { get; init; }

    /// <summary>In the device list of a PC without internet; null in every other dump, and in lists saved before 0.9.2.</summary>
    public GraphicsFacts? Graphics { get; init; }
}
