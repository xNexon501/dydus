using System.Text.RegularExpressions;
using Dydus.Core.Hardware;

namespace Dydus.Core.Drivers;

/// <summary>What to call a device, before it is put into words of one language.</summary>
/// <param name="Own">The name Windows has for it; null when it has none.</param>
/// <param name="Kind">What the offered package, or the device's IDs, say it is; <see cref="DeviceKind.Other"/> when its own name is better.</param>
/// <param name="Maker">The maker of the package or of the device, to go with the kind (or with its own name).</param>
public sealed record DeviceNaming(string? Own, DeviceKind Kind = DeviceKind.Other, string? Maker = null);

/// <summary>
/// What an offered package is for and who made it, from the source's own description. WHY: a device without a driver
/// only has its bus's name ("Network Controller", "PCI Data Acquisition ..."), which says nothing to most people; the
/// package that fits it does.
/// </summary>
public static partial class PackageNames
{
    /// <summary>
    /// Setup class names (Microsoft Learn, "System-Defined Device Setup Classes Available to Vendors"), and the words the
    /// Microsoft Update Catalog uses in its "Driver Class" field. Its "OtherHardware" says nothing, so it is not here.
    /// </summary>
    private static readonly Dictionary<string, DeviceKind> _kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Net"] = DeviceKind.Network,
        ["Networking"] = DeviceKind.Network,
        ["Bluetooth"] = DeviceKind.Bluetooth,
        ["Display"] = DeviceKind.Graphics,
        ["Video"] = DeviceKind.Graphics,
        ["MEDIA"] = DeviceKind.Audio,
        ["AudioProcessingObject"] = DeviceKind.Audio,
        ["Sound"] = DeviceKind.Audio,
        ["HDC"] = DeviceKind.Storage,
        ["SCSIAdapter"] = DeviceKind.Storage,
        ["DiskDrive"] = DeviceKind.Storage,
        ["Storage"] = DeviceKind.Storage,
        ["USB"] = DeviceKind.Usb,
        ["USBDevice"] = DeviceKind.Usb,
        ["System"] = DeviceKind.System,
        ["Camera"] = DeviceKind.Camera,
        ["Image"] = DeviceKind.Scanner,
        ["Keyboard"] = DeviceKind.Input,
        ["Mouse"] = DeviceKind.Input,
        ["HIDClass"] = DeviceKind.Input,
        ["Monitor"] = DeviceKind.Monitor,
        ["Biometric"] = DeviceKind.Biometric,
        ["Firmware"] = DeviceKind.Firmware,
        ["Processor"] = DeviceKind.Processor,
        ["Ports"] = DeviceKind.Ports,
        ["SoftwareComponent"] = DeviceKind.Component,
        ["Extension"] = DeviceKind.Extension,
    };

    /// <summary>Words that end a company's name without naming it.</summary>
    private static readonly HashSet<string> _companyWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Corporation", "Corp", "Incorporated", "Inc", "Co", "Company", "Ltd", "Limited", "LLC", "GmbH", "AG",
        "Semiconductor", "Semiconductors", "Technology", "Technologies", "Electronics",
    };

    /// <summary>
    /// The device's own name, or what the driver offered for it says it is, or its IDs when there is no offer. WHY: without a
    /// driver a device has only its bus's name ("Network Controller", "SM Bus Controller").
    /// </summary>
    public static DeviceNaming NamingOf(Device device, DriverCandidate? offer)
    {
        ArgumentNullException.ThrowIfNull(device);
        bool unnamed = (string.IsNullOrWhiteSpace(device.FriendlyName) && string.IsNullOrWhiteSpace(device.Description)) || device.DisplayName == "Unknown device";
        string? own = unnamed ? null : device.DisplayName;
        if (device.Driver is not null && (offer is null || !unnamed))
        {
            return new DeviceNaming(own);
        }

        if (offer is null)
        {
            var (byId, maker) = DeviceIdNames.Of(device);
            return new DeviceNaming(own, byId, maker);
        }

        var kind = KindOf(offer);
        return kind == DeviceKind.Other && !unnamed ? new DeviceNaming(own) : new DeviceNaming(own, kind, ShortMaker(offer.Provider));
    }

    /// <summary>What the package is for. <see cref="DeviceKind.Other"/> when the source doesn't say.</summary>
    public static DeviceKind KindOf(DriverCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        // WHY the title first: Microsoft's titles are "<maker> - <setup class> - <version>" or "<maker> <setup class>
        // Driver Update (<version>)" and name the class exactly, where the catalog's own field says "OtherHardware" for
        // most of them (12 of 16 on the dev PC, 2026-12-13).
        string[] parts = candidate.Title.Split(" - ");
        string? inTitle = parts.Length >= 3 ? parts[^2].Trim()
            : DriverUpdateTitle().Match(candidate.Title) is { Success: true } match ? match.Groups[1].Value
            : null;
        if (inTitle is not null && _kinds.TryGetValue(inTitle, out var named))
        {
            return named;
        }

        return candidate.Class is { } c && _kinds.TryGetValue(c.Trim(), out var kind) ? kind : DeviceKind.Other;
    }

    /// <summary>
    /// What a device is, from its class, or from the driver offered for it when the class doesn't say. WHY the offer first for
    /// a device without a driver: Windows has not given it a class yet, or only a general one.
    /// </summary>
    public static DeviceKind KindOf(Device device, DriverCandidate? offer)
    {
        ArgumentNullException.ThrowIfNull(device);
        var (own, offered) = (DeviceKinds.Of(device.ClassGuid), offer is null ? DeviceKind.Other : KindOf(offer));
        var (first, second) = device.Driver is null ? (offered, own) : (own, offered);
        return first == DeviceKind.Other ? second : first;
    }

    [GeneratedRegex(@"\s(\w+) Driver Update \([\d.]+\)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex DriverUpdateTitle();

    /// <summary>The maker's name as people say it: "Realtek" for "Realtek Semiconductor Corp.". Null when there is none.</summary>
    public static string? ShortMaker(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider))
        {
            return null;
        }

        string name = provider.Replace("(R)", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (name.StartsWith("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase))
        {
            return "AMD";
        }

        var words = name.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && _companyWords.Contains(words[^1].TrimEnd('.')))
        {
            words.RemoveAt(words.Count - 1);
        }

        // WHY only this one: Intel's chipset packages write it in capitals; other names in capitals are their real names.
        string result = string.Join(' ', words);
        return result == "INTEL" ? "Intel" : result.Length > 0 ? result : null;
    }
}
