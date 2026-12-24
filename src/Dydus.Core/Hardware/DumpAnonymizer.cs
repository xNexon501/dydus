using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Dydus.Core.Hardware;

/// <summary>
/// Removes data that identifies a specific unit or person from a dump, so dumps from other people can live
/// in the public repo. Hardware and compatible IDs stay: they identify the hardware
/// model, which is exactly what driver matching tests need.
/// </summary>
public static partial class DumpAnonymizer
{
    public const string MacPlaceholder = "XXXXXXXXXXXX";

    /// <summary>
    /// Non-Bluetooth enumerators whose device names are often chosen by a person (a printer named after its
    /// owner, an audio endpoint named after paired headphones): software devices and the user-mode bus (WSD).
    /// </summary>
    private static readonly HashSet<string> _personalNameEnumerators =
        new(StringComparer.OrdinalIgnoreCase) { "SWD", "UMB" };

    /// <summary>
    /// Every Bluetooth enumerator starts with this (BTH, BTHENUM, BTHLE, BTHLEDEVICE, BTHHFENUM, ...).
    /// WHY a prefix and not a list: a real scan turned up BTHHFENUM ("Anna's AirPods Hands-Free"),
    /// which a fixed list missed. Bluetooth device names are set by their owners.
    /// </summary>
    private const string BluetoothEnumeratorPrefix = "BTH";

    /// <summary>Whether the device's name may have been chosen by a person (Bluetooth, software and WSD devices).</summary>
    public static bool HasPersonalName(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return HasPersonalName(device.Enumerator ?? EnumeratorOf(device.InstanceId));
    }

    internal static bool HasPersonalName(string enumerator) =>
        enumerator.StartsWith(BluetoothEnumeratorPrefix, StringComparison.OrdinalIgnoreCase)
        || _personalNameEnumerators.Contains(enumerator);

    /// <summary>
    /// 12 hex digits standing alone look like a MAC address (Bluetooth IDs embed them).
    /// WHY the '-' exclusion: the last group of a GUID is also 12 hex digits and must survive.
    /// </summary>
    [GeneratedRegex("(?<![0-9A-Za-z-])[0-9A-Fa-f]{12}(?![0-9A-Za-z-])")]
    private static partial Regex MacLike();

    /// <summary>Anonymizes with a fresh random key, so hashes can't be linked across dumps or brute-forced.</summary>
    public static HardwareDump Anonymize(HardwareDump dump) =>
        Anonymize(dump, RandomNumberGenerator.GetBytes(32));

    /// <summary>Deterministic for a given key (used by tests).</summary>
    public static HardwareDump Anonymize(HardwareDump dump, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(dump);
        ArgumentNullException.ThrowIfNull(key);

        return dump with
        {
            Anonymized = true,
            Devices = [.. dump.Devices.Select(d => AnonymizeDevice(d, key))],

            // Same key, same hash: the releases still belong to their cards.
            Graphics = dump.Graphics is { } graphics
                ? graphics with { Amd = [.. graphics.Amd.Select(a => a with { InstanceId = AnonymizeInstanceId(a.InstanceId, key) })] }
                : null,
        };
    }

    public static string ScrubMacAddresses(string value) => MacLike().Replace(value, MacPlaceholder);

    private static Device AnonymizeDevice(Device device, byte[] key)
    {
        var enumerator = device.Enumerator ?? EnumeratorOf(device.InstanceId);
        var personalName = HasPersonalName(enumerator);
        var genericName = device.ClassDescription ?? device.ClassName ?? "Device";

        return device with
        {
            InstanceId = AnonymizeInstanceId(device.InstanceId, key),
            // Same key, same hash: the parent link between two anonymized devices survives.
            ParentInstanceId = device.ParentInstanceId is { } parent ? AnonymizeInstanceId(parent, key) : null,
            FriendlyName = personalName && device.FriendlyName is not null ? genericName : device.FriendlyName,
            Description = personalName && device.Description is not null ? genericName : device.Description,
            HardwareIds = [.. device.HardwareIds.Select(ScrubMacAddresses)],
            CompatibleIds = [.. device.CompatibleIds.Select(ScrubMacAddresses)],
            Driver = device.Driver is { MatchingDeviceId: { } matching } driver
                ? driver with { MatchingDeviceId = ScrubMacAddresses(matching) }
                : device.Driver,
        };
    }

    /// <summary>
    /// <c>ENUMERATOR\device-id\instance</c>: the instance part is where serial numbers and MAC addresses live,
    /// so it becomes a keyed hash (stable within one dump). The device-id part is kept, minus MAC addresses.
    /// </summary>
    internal static string AnonymizeInstanceId(string instanceId, byte[] key)
    {
        var parts = instanceId.Split('\\', 3);
        if (parts.Length < 2)
        {
            return "ANON_" + ShortHash(instanceId, key);
        }

        var instancePart = parts[^1];
        var kept = parts[..^1].Select(ScrubMacAddresses);
        return string.Join('\\', kept) + "\\ANON_" + ShortHash(instancePart, key);
    }

    private static string EnumeratorOf(string instanceId)
    {
        var slash = instanceId.IndexOf('\\', StringComparison.Ordinal);
        return slash > 0 ? instanceId[..slash] : instanceId;
    }

    private static string ShortHash(string value, byte[] key)
    {
        // Case-insensitive input: Windows treats instance IDs case-insensitively.
        var hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value.ToUpperInvariant()));
        return Convert.ToHexString(hash, 0, 4);
    }
}
