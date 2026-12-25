using System.Globalization;
using System.Runtime.InteropServices;
using Dydus.Core.Hardware;
using Microsoft.Win32;

namespace Dydus.Windows;

/// <summary>Reads OS version and machine identity from the registry. Read-only, no admin rights needed.</summary>
public static class SystemInfoReader
{
    public static SystemInfo Read()
    {
        // WHY the explicit 64-bit view: a 32-bit view would be redirected to WOW6432Node.
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var current = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");

        // WHY the BIOS key instead of parsing SMBIOS tables: Windows fills it from SMBIOS at boot.
        // The serial number is intentionally not read: it identifies the unit, and dumps may become public.
        using var bios = hklm.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");

        // Environment.OSVersion reports the real version on .NET 5+ (no manifest compatibility shims).
        var os = Environment.OSVersion.Version;

        return new SystemInfo
        {
            OsVersion = string.Create(CultureInfo.InvariantCulture, $"{os.Major}.{os.Minor}.{os.Build}"),
            OsBuild = os.Build,
            OsRevision = current?.GetValue("UBR") is int ubr ? ubr : null,
            OsDisplayVersion = Text(current, "DisplayVersion"),
            OsProductName = Text(current, "ProductName"),
            OsEdition = Text(current, "EditionID"),
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            SystemManufacturer = Text(bios, "SystemManufacturer"),
            SystemProductName = Text(bios, "SystemProductName"),
            SystemFamily = Text(bios, "SystemFamily"),
            SystemSku = Text(bios, "SystemSKU"),
            BaseBoardManufacturer = Text(bios, "BaseBoardManufacturer"),
            BaseBoardProduct = Text(bios, "BaseBoardProduct"),
            BiosVendor = Text(bios, "BIOSVendor"),
            BiosVersion = Text(bios, "BIOSVersion"),
            BiosReleaseDate = Text(bios, "BIOSReleaseDate"),
        };
    }

    private static string? Text(RegistryKey? key, string name) =>
        key?.GetValue(name) is string value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
