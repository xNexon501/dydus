using Dydus.Core.Hardware;

namespace Dydus.Core.DriverPackages;

/// <summary>Finds a device again after Windows changed its device tree.</summary>
public static class DeviceMatch
{
    /// <summary>
    /// The device <paramref name="before"/> as it is now. WHY not only by its instance ID: installing the driver of a bus
    /// or an audio controller makes Windows create the devices behind it anew, sometimes under another instance ID.
    /// Then it is the one new device with the same hardware ID and class; with more than one, or none, null.
    /// </summary>
    /// <param name="known">
    /// Instance IDs from before the change. WHY: another device of the same kind that was there all along is not this one.
    /// </param>
    public static Device? Find(Device before, IReadOnlyList<Device> now, IReadOnlySet<string> known)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(now);
        ArgumentNullException.ThrowIfNull(known);
        if (now.FirstOrDefault(d => Same(d.InstanceId, before.InstanceId)) is { } same)
        {
            return same;
        }

        if (before.HardwareIds.Count == 0)
        {
            return null;
        }

        // WHY a class may be missing: a device that has no driver yet has none.
        var again = now.Where(d => !known.Contains(d.InstanceId)
            && d.HardwareIds.Count > 0
            && Same(d.HardwareIds[0], before.HardwareIds[0])
            && (d.ClassName is null || before.ClassName is null || Same(d.ClassName, before.ClassName))).Take(2).ToList();
        return again.Count == 1 ? again[0] : null;
    }

    /// <summary>Nothing that decides which driver fits <paramref name="a"/> is different on <paramref name="b"/>.</summary>
    public static bool IsUnchanged(Device a, Device b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        return Same(a.InstanceId, b.InstanceId)
            && a.Driver == b.Driver
            && a.ProblemCode == b.ProblemCode
            && a.HardwareIds.SequenceEqual(b.HardwareIds, StringComparer.OrdinalIgnoreCase)
            && a.CompatibleIds.SequenceEqual(b.CompatibleIds, StringComparer.OrdinalIgnoreCase)
            && a.ExtensionConfigurations.SequenceEqual(b.ExtensionConfigurations, StringComparer.OrdinalIgnoreCase);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
