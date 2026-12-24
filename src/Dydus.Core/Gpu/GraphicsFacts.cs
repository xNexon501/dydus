namespace Dydus.Core.Gpu;

/// <summary>
/// What the lookups of the graphics card makers need to know about a PC and its device list does not say. Only in the list of a PC
/// without internet: another PC asks the makers for it.
/// </summary>
public sealed record GraphicsFacts
{
    /// <summary>NVIDIA has packages of their own for laptops.</summary>
    public required bool Laptop { get; init; }

    /// <summary>The cards that run AMD's driver.</summary>
    /// <remarks>WHY not a default value: the JSON reader sets a property the file doesn't have to null.</remarks>
    public IReadOnlyList<AmdInstalled> Amd { get => field ?? []; init; }

    /// <summary>What the list says about one AMD card; null when it says nothing.</summary>
    public AmdInstalled? AmdOf(string instanceId) =>
        Amd.FirstOrDefault(a => string.Equals(a?.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>The release an AMD card runs. WHY apart from the device's driver: AMD keeps it in the driver's registry key.</summary>
/// <param name="Build">The internal build, see <see cref="AmdRelease"/>. It decides what is newer.</param>
/// <param name="Version">The version AMD shows people, e.g. <c>26.11.2</c>.</param>
public sealed record AmdInstalled(string InstanceId, string? Build, string? Version);
