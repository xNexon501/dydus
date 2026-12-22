using System.ComponentModel;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.ApplicationInstallationAndServicing;

namespace Dydus.Windows;

/// <summary>An installed MSI package.</summary>
/// <param name="Code">Its product code, with braces.</param>
/// <param name="Version">Its <c>ProductVersion</c>; null for one of a user alone, which is not looked into.</param>
/// <param name="ForUser">
/// Installed for the current user alone. WHY told apart: that takes no administrator rights, so any program of the user can
/// make one that claims any code, and Windows Installer picks it before the one of the whole PC. Changing it with
/// administrator rights would run what that program put into it.
/// </param>
public sealed record MsiProduct(string Code, string? Version, bool ForUser);

/// <summary>Reads MSI packages and what Windows Installer has installed. Nothing here changes anything.</summary>
public static unsafe class Msi
{
    private const int MaxProducts = 100;
    private const int MaxProperties = 1000;
    private const int MaxValueChars = 64 * 1024;

    /// <summary>A product code with its braces, and the null character after it.</summary>
    private const int CodeBuffer = 39;

    /// <summary>The <c>Property</c> table of a package. Run it only on a package whose signature was checked.</summary>
    /// <exception cref="Win32Exception">Not an MSI package, or it can't be read.</exception>
    public static IReadOnlyDictionary<string, string> ReadProperties(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            throw new PlatformNotSupportedException("DYDUŚ needs Windows 10 or newer.");
        }

        var properties = new Dictionary<string, string>(StringComparer.Ordinal);

        // A null mode is MSIDBOPEN_READONLY.
        MSIHANDLE database = default;
        fixed (char* file = path)
        {
            Check(PInvoke.MsiOpenDatabase(file, default, &database));
        }

        try
        {
            MSIHANDLE view = default;
            fixed (char* query = "SELECT `Property`, `Value` FROM `Property`")
            {
                Check(PInvoke.MsiDatabaseOpenView(database, query, &view));
            }

            try
            {
                Check(PInvoke.MsiViewExecute(view, default));
                while (properties.Count < MaxProperties)
                {
                    MSIHANDLE record = default;
                    uint fetched = PInvoke.MsiViewFetch(view, &record);
                    if (fetched == (uint)WIN32_ERROR.ERROR_NO_MORE_ITEMS)
                    {
                        break;
                    }

                    Check(fetched);
                    try
                    {
                        properties[Text(record, 1)] = Text(record, 2);
                    }
                    finally
                    {
                        _ = PInvoke.MsiCloseHandle(record);
                    }
                }
            }
            finally
            {
                _ = PInvoke.MsiCloseHandle(view);
            }
        }
        finally
        {
            _ = PInvoke.MsiCloseHandle(database);
        }

        return properties;
    }

    /// <summary>
    /// The installed packages that share <paramref name="upgradeCode"/>: the versions of one program. WHY each one's own package
    /// is asked for the code too: Windows Installer also takes the list from the user's part of the registry, where any program
    /// can write, and does not check it (tried: it returned an unrelated program of the whole PC, and one that did not exist).
    /// Windows' copy of an installed package is in a folder only administrators can write to.
    /// </summary>
    /// <exception cref="Win32Exception">Windows Installer could not say.</exception>
    public static IReadOnlyList<MsiProduct> FindProducts(string upgradeCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(upgradeCode);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            throw new PlatformNotSupportedException("DYDUŚ needs Windows 10 or newer.");
        }

        var products = new List<MsiProduct>();
        Span<char> code = stackalloc char[CodeBuffer];
        for (uint i = 0; i < MaxProducts; i++)
        {
            uint result = PInvoke.MsiEnumRelatedProducts(upgradeCode, i, code);
            if (result == (uint)WIN32_ERROR.ERROR_NO_MORE_ITEMS)
            {
                break;
            }

            Check(result);
            string product = new(code[..(CodeBuffer - 1)]);
            if (IsForUser(product))
            {
                products.Add(new MsiProduct(product, null, ForUser: true));
            }
            else if (MachinePackage(product) is { } package
                && ReadProperties(package) is var properties
                && string.Equals(properties.GetValueOrDefault("UpgradeCode"), upgradeCode, StringComparison.OrdinalIgnoreCase)
                && string.Equals(properties.GetValueOrDefault("ProductCode"), product, StringComparison.OrdinalIgnoreCase))
            {
                products.Add(new MsiProduct(product, properties.GetValueOrDefault("ProductVersion"), ForUser: false));
            }
        }

        return products;
    }

    /// <summary>Windows' own copy of a package that is installed for the whole PC; null when it is not, or the copy is gone.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static string? MachinePackage(string productCode)
    {
        Span<char> buffer = new char[1024];
        uint length = (uint)buffer.Length;
        fixed (char* code = productCode)
        fixed (char* property = "LocalPackage")
        fixed (char* value = buffer)
        {
            uint result = PInvoke.MsiGetProductInfoEx(code, default, MSIINSTALLCONTEXT.MSIINSTALLCONTEXT_MACHINE, property, value, &length);
            return result == 0 && new string(buffer[..(int)length]) is { Length: > 0 } path && File.Exists(path) ? path : null;
        }
    }

    /// <summary>Whether a package with this product code is installed for the current user alone (<see cref="MsiProduct"/>).</summary>
    public static bool IsForUser(string productCode)
    {
        ArgumentException.ThrowIfNullOrEmpty(productCode);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            throw new PlatformNotSupportedException("DYDUŚ needs Windows 10 or newer.");
        }

        return IsIn(productCode, MSIINSTALLCONTEXT.MSIINSTALLCONTEXT_USERUNMANAGED) || IsIn(productCode, MSIINSTALLCONTEXT.MSIINSTALLCONTEXT_USERMANAGED);
    }

    /// <summary>WHY every answer but "unknown product" counts as there: it only makes the caller more careful.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static bool IsIn(string productCode, MSIINSTALLCONTEXT context)
    {
        fixed (char* code = productCode)
        fixed (char* state = "State")
        {
            return PInvoke.MsiGetProductInfoEx(code, default, context, state, default, null) != (uint)WIN32_ERROR.ERROR_UNKNOWN_PRODUCT;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0")]
    private static string Text(MSIHANDLE record, uint field)
    {
        Span<char> buffer = new char[256];
        uint length = (uint)buffer.Length;
        uint result = Read(buffer, ref length);
        if (result == (uint)WIN32_ERROR.ERROR_MORE_DATA && length < MaxValueChars)
        {
            // The length comes back without the null character that has to fit too.
            buffer = new char[length + 1];
            length = (uint)buffer.Length;
            result = Read(buffer, ref length);
        }

        Check(result);
        return new string(buffer[..(int)length]);

        uint Read(Span<char> into, ref uint chars)
        {
            fixed (char* start = into)
            fixed (uint* count = &chars)
            {
                return PInvoke.MsiRecordGetString(record, field, start, count);
            }
        }
    }

    private static void Check(uint error)
    {
        if (error != 0)
        {
            throw new Win32Exception((int)error);
        }
    }
}
