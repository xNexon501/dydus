using Dydus.Core.Hardware;

namespace Dydus.Sources.Oem;

public enum OemVendor
{
    Dell,
    Hp,
    Lenovo,
    Acer,
}

/// <summary>
/// The PC maker and the model key its driver catalog is organized by, read from SMBIOS. Null for any other maker,
/// and for a PC whose SMBIOS lacks the key: then the PC is simply not looked up in an OEM catalog.
/// </summary>
/// <param name="Id">
/// Dell: the System SKU (4 hex digits, upper case), which Dell's catalog index calls the BIOS system ID.
/// HP: the baseboard product (4 hex digits, lower case, as HP's reference file URLs spell it).
/// Lenovo: the machine type, the first 4 characters of the product name (upper case).
/// Acer: the product name as SMBIOS gives it (e.g. "TravelMate P614-53"), which Acer's catalog uses as the model name.
/// </param>
public sealed record OemMachine(OemVendor Vendor, string Id)
{
    public static OemMachine? From(SystemInfo system)
    {
        ArgumentNullException.ThrowIfNull(system);
        string maker = system.SystemManufacturer?.Trim() ?? "";

        // Alienware is Dell's brand: its PCs name it as the maker, their SKUs are in Dell's catalog index.
        if (maker.StartsWith("Dell", StringComparison.OrdinalIgnoreCase) || maker.Equals("Alienware", StringComparison.OrdinalIgnoreCase))
        {
            return Hex4(system.SystemSku) is { } sku ? new OemMachine(OemVendor.Dell, sku.ToUpperInvariant()) : null;
        }

        if (maker.Equals("HP", StringComparison.OrdinalIgnoreCase) || maker.StartsWith("Hewlett-Packard", StringComparison.OrdinalIgnoreCase))
        {
            return Hex4(system.BaseBoardProduct) is { } board ? new OemMachine(OemVendor.Hp, board.ToLowerInvariant()) : null;
        }

        if (maker.Equals("LENOVO", StringComparison.OrdinalIgnoreCase))
        {
            string product = system.SystemProductName?.Trim() ?? "";
            return product.Length >= 4 && product[..4].All(char.IsAsciiLetterOrDigit)
                ? new OemMachine(OemVendor.Lenovo, product[..4].ToUpperInvariant())
                : null;
        }

        if (maker.Equals("Acer", StringComparison.OrdinalIgnoreCase))
        {
            return system.SystemProductName?.Trim() is { Length: > 0 } product ? new OemMachine(OemVendor.Acer, product) : null;
        }

        return null;
    }

    private static string? Hex4(string? value)
    {
        string v = value?.Trim() ?? "";
        return v.Length == 4 && v.All(char.IsAsciiHexDigit) ? v : null;
    }
}
