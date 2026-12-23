using System.Text.RegularExpressions;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>Which devices are looked up in the Microsoft Update Catalog, and by which of their IDs.</summary>
internal static partial class CatalogQueries
{
    /// <summary>A device rarely has more than four IDs worth a search; the limit is for one that lists dozens.</summary>
    internal const int MaxPerDevice = 6;

    /// <summary>Driver classes where an outdated OEM driver matters most (by class name, as SetupAPI reports it).</summary>
    private static readonly HashSet<string> _priorityClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Net", "Display", "MEDIA", "Bluetooth",
    };

    /// <summary>
    /// The devices with something to search for, most valuable first: without a driver or with a problem, then with a
    /// maker's driver (<c>oem*.inf</c>) in the network, display, audio and Bluetooth classes, then with any other maker's
    /// driver, then with a driver that came with Windows. WHY an order when all of them are asked about: the catalog can
    /// still ask to slow down, and then the ones that matter less are left for later.
    /// </summary>
    public static IReadOnlyList<Device> Order(IEnumerable<Device> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return [.. devices.Where(d => IdsFor(d).Count > 0).OrderBy(Tier)];
    }

    private static int Tier(Device device) =>
        device.Driver is null || device.ProblemCode is > 0 ? 0
        : !HasMakersDriver(device) ? 3
        : device.ClassName is { } cls && _priorityClasses.Contains(cls) ? 1
        : 2;

    private static bool HasMakersDriver(Device device) =>
        device.Driver?.InfPath is { } inf && inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The IDs to search for, most specific first: every ID a better driver could match on, down to the one the installed
    /// driver matched on. WHY all of them and not the first with results: a maker often lists a newer driver only under
    /// another of the device's IDs, and stopping early made every check find something else.
    /// <para>Left out, because they find nothing or only repeat another search:</para>
    /// <list type="bullet">
    /// <item>IDs with braces (<c>BTHENUM\{guid}...</c>): the catalog answers them with a busy page, every time (2026-11-29);</item>
    /// <item>an ID with <c>&amp;REV_</c> when the one without it is searched too, and the longer <c>&amp;CC_</c>: the search
    /// also finds every ID that starts with the asked one;</item>
    /// <item><c>*INTC1041</c> next to <c>ACPI\INTC1041</c>, and IDs of what the device does (<c>&amp;UP:</c>, <c>COMPAT_VID_</c>);</item>
    /// <item>for a device that runs a driver from Windows, IDs that don't name its maker: they belong to any device of the
    /// kind, and Windows' own driver is the right one for those; and keyboards, mice and monitors, whose makers' files
    /// have small version numbers (1.x), which never count as newer than Windows' 10.0 (<see cref="DriverRanker.MakerFirstClasses"/>).</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> IdsFor(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        IReadOnlyList<string> usable = DriverRanker.UsableIds(device);
        string? match = null;
        if (DriverRanker.InstalledMatchIndex(device) is { } installed && installed < usable.Count)
        {
            usable = [.. usable.Take(installed + 1)];
            match = usable[installed];
        }

        bool fromWindows = device.Driver is not null && !HasMakersDriver(device);
        var all = usable.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = new List<string>();
        for (int i = 0; i < usable.Count; i++)
        {
            string id = usable[i];
            bool generic = fromWindows || i >= device.HardwareIds.Count;
            if (id.IndexOfAny(['{', '}']) >= 0
                || (generic && (fromWindows || id != match) && !NamesDevice(id))
                || (fromWindows && IsPlainKind(id))
                || (id != match && Repeats(id, all)))
            {
                continue;
            }

            if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                ids.Add(id);
            }
        }

        // The ID of the installed driver is the last one, and newer packages of the same driver list it, so it always stays.
        return ids.Count <= MaxPerDevice ? ids : [.. ids.Take(MaxPerDevice - 1), ids[^1]];
    }

    /// <summary>Names the maker and the device, not only the maker or what kind of device it is.</summary>
    private static bool NamesDevice(string id) =>
        DriverRanker.NamesMaker(id)
        && !id.Contains("&CC_", StringComparison.OrdinalIgnoreCase)
        && !id.Contains("COMPAT_VID_", StringComparison.OrdinalIgnoreCase)
        && (!id.StartsWith(@"PCI\", StringComparison.OrdinalIgnoreCase) || id.Contains("&DEV_", StringComparison.OrdinalIgnoreCase));

    private static bool IsPlainKind(string id) =>
        id.StartsWith(@"HID\", StringComparison.OrdinalIgnoreCase) || id.StartsWith(@"MONITOR\", StringComparison.OrdinalIgnoreCase);

    private static bool Repeats(string id, HashSet<string> all) =>
        id.Contains("&UP:", StringComparison.OrdinalIgnoreCase)
        || (Revision().Replace(id, "") is var plain && plain.Length < id.Length && all.Contains(plain))
        || (LongClassCode().IsMatch(id) && all.Contains(id[..^2]))
        || (id.StartsWith('*') && all.Contains(@"ACPI\" + id[1..]));

    [GeneratedRegex("&REV_[0-9A-F]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Revision();

    [GeneratedRegex("&CC_[0-9A-F]{6}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LongClassCode();
}
