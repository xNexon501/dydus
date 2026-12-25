using System.ComponentModel;
using System.Runtime.Versioning;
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

/// <summary>A file of an MSI package.</summary>
/// <param name="Key">Its name in the package's cabinet.</param>
/// <param name="Path">Its path below the installation folder.</param>
public sealed record MsiFile(string Key, string Path);

/// <summary>Reads MSI packages and what Windows Installer has installed. Nothing here changes anything.</summary>
public static unsafe class Msi
{
    private const int MaxProducts = 100;
    private const int MaxProperties = 1000;
    private const int MaxValueChars = 64 * 1024;

    /// <summary>WHY this many: Intel's Bluetooth package has 33. It also bounds folders, components and streams.</summary>
    private const int MaxFiles = 10_000;

    /// <summary>Of folders in folders. Also ends a table whose folders are each other's parents.</summary>
    private const int MaxDepth = 32;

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

        return Rows(path, "SELECT `Property`, `Value` FROM `Property`", 2, MaxProperties).ToDictionary(r => r[0], r => r[1], StringComparer.Ordinal);
    }

    /// <summary>
    /// The files a package would install, with the path each one gets below the installation folder. Run it only on a package whose signature was
    /// checked. The paths are what the package says: check them before writing anything there.
    /// </summary>
    /// <exception cref="Win32Exception">Not an MSI package, or it can't be read.</exception>
    /// <exception cref="InvalidDataException">Its tables contradict each other.</exception>
    public static IReadOnlyList<MsiFile> ReadFiles(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            throw new PlatformNotSupportedException("DYDUŚ needs Windows 10 or newer.");
        }

        // WHY no duplicates to think of: the first column is each table's key, and Windows Installer keeps keys unique.
        var folders = Rows(path, "SELECT `Directory`, `Directory_Parent`, `DefaultDir` FROM `Directory`", 3, MaxFiles)
            .ToDictionary(r => r[0], r => (Parent: r[1], Name: r[2]), StringComparer.Ordinal);
        var components = Rows(path, "SELECT `Component`, `Directory_` FROM `Component`", 2, MaxFiles).ToDictionary(r => r[0], r => r[1], StringComparer.Ordinal);
        return [.. Rows(path, "SELECT `File`, `Component_`, `FileName` FROM `File`", 3, MaxFiles)
            .Select(r => new MsiFile(r[0], Folder(r[1]) is { Length: > 0 } folder ? $@"{folder}\{LongName(r[2])}" : LongName(r[2])))];

        string Folder(string component)
        {
            var parts = new Stack<string>();
            string? at = components.GetValueOrDefault(component);

            // The root folder is its own parent or has none; its name only says "SourceDir".
            for (int depth = 0; at is not null && folders.TryGetValue(at, out var folder); depth++)
            {
                if (folder.Parent.Length == 0 || folder.Parent == at)
                {
                    return string.Join('\\', parts);
                }

                if (depth > MaxDepth)
                {
                    break;
                }

                // "target:source", and "." for "the same folder as the parent".
                if (LongName(folder.Name.Split(':')[0]) is var name and not ".")
                {
                    parts.Push(name);
                }

                at = folder.Parent;
            }

            throw new InvalidDataException($"The package names no folder for {component}.");
        }

        // "SHORT~1.INF|long name.inf"
        static string LongName(string name) => name[(name.IndexOf('|', StringComparison.Ordinal) + 1)..];
    }

    /// <summary>
    /// Writes the one cabinet a package carries inside itself to <paramref name="target"/>, a new file. The files in it are named by <see cref="MsiFile.Key"/>.
    /// </summary>
    /// <exception cref="Win32Exception">Not an MSI package, or it can't be read.</exception>
    /// <exception cref="InvalidDataException">It has none, more than one, or a larger one than <paramref name="maxBytes"/>.</exception>
    /// <exception cref="IOException">Writing failed.</exception>
    public static void SaveCabinet(string path, string target, long maxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10))
        {
            throw new PlatformNotSupportedException("DYDUŚ needs Windows 10 or newer.");
        }

        // A name after "#" is one of the package's own streams.
        if (Rows(path, "SELECT `Cabinet` FROM `Media`", 1, MaxProperties) is not [[['#', .. var name]]])
        {
            throw new InvalidDataException("The package does not carry exactly one cabinet inside itself.");
        }

        if (!SaveStream(path, name, target, maxBytes))
        {
            throw new InvalidDataException($"The package names the cabinet {name}, which it does not have.");
        }
    }

    /// <returns>Whether the package has a stream of this name.</returns>
    [SupportedOSPlatform("windows10.0")]
    private static bool SaveStream(string path, string name, string target, long maxBytes)
    {
        bool found = false;
        Read(path, "SELECT `Name`, `Data` FROM `_Streams`", MaxFiles, record =>
        {
            if (!found && Text(record, 1) == name)
            {
                found = true;
                SaveStream(record, 2, target, maxBytes);
            }
        });
        return found;
    }

    [SupportedOSPlatform("windows10.0")]
    private static void SaveStream(MSIHANDLE record, uint field, string target, long maxBytes)
    {
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        byte[] buffer = new byte[1 << 20];
        long total = 0;
        while (true)
        {
            uint count = (uint)buffer.Length;
            fixed (byte* start = buffer)
            {
                Check(PInvoke.MsiRecordReadStream(record, field, new PSTR(start), &count));
            }

            if (count == 0)
            {
                return;
            }

            if ((total += count) > maxBytes)
            {
                throw new InvalidDataException($"The package's cabinet is larger than {maxBytes} bytes.");
            }

            output.Write(buffer, 0, (int)count);
        }
    }

    /// <summary>Every row of a query, as text.</summary>
    [SupportedOSPlatform("windows10.0")]
    private static List<string[]> Rows(string path, string query, int fields, int maxRows)
    {
        var rows = new List<string[]>();
        Read(path, query, maxRows, record => rows.Add([.. Enumerable.Range(1, fields).Select(f => Text(record, (uint)f))]));
        return rows;
    }

    /// <summary>
    /// Hands every row of a query to <paramref name="row"/>. The package is opened for reading only. More rows than
    /// <paramref name="maxRows"/> count as a package that can't be read.
    /// </summary>
    [SupportedOSPlatform("windows10.0")]
    private static void Read(string path, string query, int maxRows, Action<MSIHANDLE> row)
    {
        // A null mode is MSIDBOPEN_READONLY.
        MSIHANDLE database = default;
        fixed (char* file = path)
        {
            Check(PInvoke.MsiOpenDatabase(file, default, &database));
        }

        try
        {
            MSIHANDLE view = default;
            fixed (char* text = query)
            {
                Check(PInvoke.MsiDatabaseOpenView(database, text, &view));
            }

            try
            {
                Check(PInvoke.MsiViewExecute(view, default));
                for (int rows = 0; ; rows++)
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
                        if (rows >= maxRows)
                        {
                            throw new Win32Exception((int)WIN32_ERROR.ERROR_INSTALL_PACKAGE_INVALID);
                        }

                        row(record);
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
    [SupportedOSPlatform("windows10.0")]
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
    [SupportedOSPlatform("windows10.0")]
    private static bool IsIn(string productCode, MSIINSTALLCONTEXT context)
    {
        fixed (char* code = productCode)
        fixed (char* state = "State")
        {
            return PInvoke.MsiGetProductInfoEx(code, default, context, state, default, null) != (uint)WIN32_ERROR.ERROR_UNKNOWN_PRODUCT;
        }
    }

    [SupportedOSPlatform("windows10.0")]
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
