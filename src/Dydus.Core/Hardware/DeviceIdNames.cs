using System.Text.RegularExpressions;

namespace Dydus.Core.Hardware;

/// <summary>
/// What a device without a driver is and who made it, from its IDs. WHY not a database of devices: somebody would have to keep
/// it up to date for ever. The class codes are a fixed standard (PCI-SIG "PCI Code and ID Assignment", USB-IF "Defined Class
/// Codes"), and a maker missing from the short lists only leaves the name shorter.
/// </summary>
public static partial class DeviceIdNames
{
    /// <summary>Vendor IDs of PCI devices and of HD Audio codecs, which use the same ones.</summary>
    private static readonly Dictionary<string, string> _pci = new(StringComparer.OrdinalIgnoreCase)
    {
        ["8086"] = "Intel",
        ["8087"] = "Intel",
        ["1002"] = "AMD",
        ["1022"] = "AMD",
        ["10DE"] = "NVIDIA",
        ["10EC"] = "Realtek",
        ["14C3"] = "MediaTek",
        ["14E4"] = "Broadcom",
        ["168C"] = "Qualcomm",
        ["17CB"] = "Qualcomm",
        ["1969"] = "Qualcomm",
        ["1B21"] = "ASMedia",
        ["197B"] = "JMicron",
        ["1106"] = "VIA",
        ["1912"] = "Renesas",
        ["11AB"] = "Marvell",
        ["1B4B"] = "Marvell",
        ["144D"] = "Samsung",
        ["15B7"] = "Western Digital",
        ["1344"] = "Micron",
        ["C0A9"] = "Micron",
        ["1C5C"] = "SK hynix",
        ["1E0F"] = "KIOXIA",
        ["1987"] = "Phison",
        ["126F"] = "Silicon Motion",
        ["2646"] = "Kingston",
        ["1CC1"] = "ADATA",
        ["1217"] = "O2Micro",
        ["1180"] = "Ricoh",
        ["14F1"] = "Conexant",
        ["1013"] = "Cirrus Logic",
        ["1414"] = "Microsoft",
        ["15AD"] = "VMware",
        ["1AF4"] = "Red Hat",
    };

    private static readonly Dictionary<string, string> _usb = new(StringComparer.OrdinalIgnoreCase)
    {
        ["8087"] = "Intel",
        ["8086"] = "Intel",
        ["0BDA"] = "Realtek",
        ["0E8D"] = "MediaTek",
        ["0A5C"] = "Broadcom",
        ["0CF3"] = "Qualcomm",
        ["174C"] = "ASMedia",
        ["152D"] = "JMicron",
        ["2109"] = "VIA",
        ["04E8"] = "Samsung",
        ["0951"] = "Kingston",
        ["045E"] = "Microsoft",
        ["046D"] = "Logitech",
        ["1532"] = "Razer",
        ["1038"] = "SteelSeries",
        ["1B1C"] = "Corsair",
        ["04F3"] = "ELAN",
        ["06CB"] = "Synaptics",
        ["138A"] = "Synaptics",
        ["27C6"] = "Goodix",
        ["10C4"] = "Silicon Labs",
        ["0403"] = "FTDI",
        ["067B"] = "Prolific",
        ["1A86"] = "WCH",
        ["0B05"] = "ASUS",
        ["413C"] = "Dell",
        ["03F0"] = "HP",
        ["17EF"] = "Lenovo",
        ["05AC"] = "Apple",
        ["054C"] = "Sony",
        ["04A9"] = "Canon",
        ["04B8"] = "Epson",
        ["04F9"] = "Brother",
    };

    /// <summary>The letters an ACPI ID starts with. WHY a number among them: Realtek uses its PCI one there.</summary>
    private static readonly Dictionary<string, string> _acpi = new(StringComparer.OrdinalIgnoreCase)
    {
        ["INT"] = "Intel",
        ["INTC"] = "Intel",
        ["AMD"] = "AMD",
        ["AMDI"] = "AMD",
        ["NVDA"] = "NVIDIA",
        ["QCOM"] = "Qualcomm",
        ["10EC"] = "Realtek",
        ["MSFT"] = "Microsoft",
        ["ELAN"] = "ELAN",
        ["SYNA"] = "Synaptics",
        ["GXFP"] = "Goodix",
        ["GDIX"] = "Goodix",
        ["WACF"] = "Wacom",
        ["CSC"] = "Cirrus Logic",
        ["ACER"] = "Acer",
        ["ASUS"] = "ASUS",
        ["ATK"] = "ASUS",
        ["DELL"] = "Dell",
        ["HPQ"] = "HP",
        ["HPIC"] = "HP",
        ["LEN"] = "Lenovo",
    };

    /// <returns><see cref="DeviceKind.Other"/> and null for what the IDs don't say.</returns>
    public static (DeviceKind Kind, string? Maker) Of(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        List<string> ids = [.. device.HardwareIds, .. device.CompatibleIds];
        if (ids.Count == 0)
        {
            return (DeviceKind.Other, null);
        }

        string bus = ids[0].Split('\\')[0].ToUpperInvariant();
        return bus switch
        {
            "PCI" => (PciKind(First(ids, PciClass())), _pci.GetValueOrDefault(First(ids, Vendor()))),
            "HDAUDIO" => (ids.Any(i => i.Contains("FUNC_01", StringComparison.OrdinalIgnoreCase)) ? DeviceKind.Audio : DeviceKind.Other, _pci.GetValueOrDefault(First(ids, Vendor()))),
            "USB" => (UsbKind(First(ids, UsbClass())), _usb.GetValueOrDefault(First(ids, UsbVendor()))),
            "ACPI" => (DeviceKind.Other, _acpi.GetValueOrDefault(First(ids, AcpiVendor()))),
            _ => (DeviceKind.Other, null),
        };
    }

    /// <summary>
    /// What to look for in Microsoft's catalog by hand: the chip without the board it is on. WHY wider than our own search: that one
    /// looks for a driver that fits exactly and found none; a person can judge one made for another board. Null without any ID.
    /// </summary>
    public static string? SearchTerm(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        string? id = device.HardwareIds.Count > 0 ? device.HardwareIds[0] : null;
        if (id is null)
        {
            return null;
        }

        // WHY put together: the packages list ACPI\INT34C6. For Windows' longer form of the same ID the catalog finds nothing
        // (tried 2026-12-24).
        return AcpiLong().Match(id) is { Success: true } acpi ? $@"ACPI\{acpi.Groups[1].Value}{acpi.Groups[2].Value}"
            : Chip().Match(id) is { Success: true } chip ? chip.Value
            : id;
    }

    /// <summary>Base class and subclass, e.g. 0280.</summary>
    private static DeviceKind PciKind(string code) => code switch
    {
        "0401" or "0403" => DeviceKind.Audio,
        "0700" => DeviceKind.Ports,
        "0C03" => DeviceKind.Usb,
        "0D11" => DeviceKind.Bluetooth,

        // WHY: Intel's management engine, "PCI Simple Communications Controller" without its driver.
        "0780" => DeviceKind.System,
        "0C05" or "0C80" => DeviceKind.System,
        _ when code.Length == 4 => code[..2] switch
        {
            "01" => DeviceKind.Storage,
            "02" => DeviceKind.Network,
            "03" => DeviceKind.Graphics,
            "09" => DeviceKind.Input,

            // Memory, bridges, timers and card slots, encryption, signal processing (power and temperature): parts of the chipset.
            "05" or "06" or "08" or "10" or "11" => DeviceKind.System,
            _ => DeviceKind.Other,
        },
        _ => DeviceKind.Other,
    };

    /// <summary>The class, with subclass and protocol when the ID has them, e.g. <c>E0&amp;SUBCLASS_01&amp;PROT_01</c>.</summary>
    private static DeviceKind UsbKind(string code) => code.ToUpperInvariant() switch
    {
        "E0&SUBCLASS_01&PROT_01" => DeviceKind.Bluetooth,
        ['0', '1', ..] => DeviceKind.Audio,
        ['0', '3', ..] => DeviceKind.Input,
        ['0', '6', ..] => DeviceKind.Scanner,
        ['0', '8', ..] => DeviceKind.Storage,
        ['0', 'E', ..] => DeviceKind.Camera,
        _ => DeviceKind.Other,
    };

    /// <summary>The first group of the first ID that matches; empty for none.</summary>
    private static string First(IEnumerable<string> ids, Regex pattern) =>
        ids.Select(i => pattern.Match(i)).FirstOrDefault(m => m.Success)?.Groups[1].Value ?? "";

    [GeneratedRegex(@"[\\&]CC_([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PciClass();

    [GeneratedRegex(@"[\\&]VEN_([0-9A-F]{4})(?:&|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Vendor();

    [GeneratedRegex(@"^USB\\Class_([0-9A-F]{2}(?:&SubClass_[0-9A-F]{2}&Prot_[0-9A-F]{2})?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsbClass();

    [GeneratedRegex(@"^USB\\VID_([0-9A-F]{4})&", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsbVendor();

    /// <summary><c>ACPI\VEN_INT&amp;DEV_34C6</c>, or <c>ACPI\INT34C6</c>: three or four characters and the device's four digits.</summary>
    [GeneratedRegex(@"^ACPI\\(?:VEN_)?([0-9A-Z]{3,4}?)(?:&DEV_)?[0-9A-F]{4}(?:&|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AcpiVendor();

    [GeneratedRegex(@"^ACPI\\VEN_([0-9A-Z]{3,4})&DEV_([0-9A-F]{4})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AcpiLong();

    [GeneratedRegex(@"VEN_[0-9A-F]{4}&DEV_[0-9A-F]{4}|VID_[0-9A-F]{4}&PID_[0-9A-F]{4}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Chip();
}
