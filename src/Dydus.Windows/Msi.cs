using System.ComponentModel;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.ApplicationInstallationAndServicing;

namespace Dydus.Windows;

/// <summary>An installed MSI package.</summary>
/// <param name="Code">Its product code, with braces.</param>
/// <param name="ForUser">
/// Installed for the current user alone. WHY told apart: that takes no administrator rights, so any program of the user can
/// make one that claims any code, and Windows Installer picks it before the one of the whole PC. Changing it with
/// administrator rights would run what that program put into it.
/// </param>
public sealed record MsiProduct(string Code, bool ForUser);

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

    /// <summary>The installed packages that share <paramref name="upgradeCode"/>: the versions of one program.</summary>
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
        while (products.Count < MaxProducts)
        {
            uint result = PInvoke.MsiEnumRelatedProducts(upgradeCode, (uint)products.Count, code);
            if (result == (uint)WIN32_ERROR.ERROR_NO_MORE_ITEMS)
            {
                break;
            }

            Check(result);
            string product = new(code[..(CodeBuffer - 1)]);
            products.Add(new MsiProduct(product, IsForUser(product)));
        }

        return products;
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
