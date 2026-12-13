namespace Dydus.Core.Hardware;

/// <summary>
/// Software components: Windows creates one for an <c>AddComponent</c> line of another device's INF, and its hardware
/// ID starts with <c>SWC\</c> (Microsoft Learn, "Using a Component INF File"). After a Windows reinstall it exists only
/// once that other device has its driver.
/// </summary>
public static class SoftwareComponents
{
    /// <summary>WHY a limit: a damaged dump could name parents in a circle.</summary>
    private const int MaxDepth = 32;

    public static bool IsComponent(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.HardwareIds.Any(id => id.StartsWith(@"SWC\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The device a component was made for: the first one up the tree that is no component itself. Null when unknown.</summary>
    /// <param name="find">The device with an instance ID, or null.</param>
    public static Device? Owner(Device component, Func<string, Device?> find)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(find);
        var current = component;
        for (int i = 0; i < MaxDepth; i++)
        {
            if (current.ParentInstanceId is not { } parent || find(parent) is not { } up)
            {
                return null;
            }

            if (!IsComponent(up))
            {
                return up;
            }

            current = up;
        }

        return null;
    }
}
