using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Dydus.Core.DriverPackages;
using Dydus.Core.Inf;
using Windows.Win32;

namespace Dydus.Windows;

/// <summary>A published INF that could not be read while listing the store, and why.</summary>
public sealed record UnreadPackage(string PublishedName, string Error);

/// <summary>
/// The third-party driver packages in the driver store: listed from the published <c>oem&lt;N&gt;.inf</c> files in
/// the Windows INF folder, each read from its driver store copy. Inbox packages (shipped with Windows) are never
/// listed, so never removed. Listing needs no admin rights; removing does.
/// </summary>
public static partial class DriverStore
{
    /// <summary>More third-party packages than any real PC has; the rest are not listed.</summary>
    private const int MaxPackages = 4096;

    /// <summary><c>%windir%\INF</c>, where Windows publishes every package's INF.</summary>
    public static string InfFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");

    /// <summary>Every readable third-party package. <paramref name="unread"/> gets the ones that could not be read.</summary>
    public static IReadOnlyList<StorePackage> ReadPackages(out IReadOnlyList<UnreadPackage> unread)
    {
        var packages = new List<StorePackage>();
        var failed = new List<UnreadPackage>();
        var names = Directory.EnumerateFiles(InfFolder, "oem*.inf")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(IsPublishedName)
            .Take(MaxPackages);
        foreach (string name in names)
        {
            try
            {
                string storeInf = DriverBackup.DriverStoreInf(name);
                packages.Add(new StorePackage
                {
                    PublishedName = name,
                    OriginalName = Path.GetFileName(storeInf),
                    Inf = DriverInf.Load(storeInf),
                    Size = FolderSize(Path.GetDirectoryName(storeInf)!),
                });
            }
            catch (Exception ex) when (ex is Win32Exception or InfFormatException or IOException or UnauthorizedAccessException)
            {
                failed.Add(new UnreadPackage(name, ex.Message));
            }
        }

        unread = failed;
        return packages;
    }

    /// <summary>
    /// The published names and DriverStore folders of the packages whose own INF is called <paramref name="originalName"/>.
    /// WHY not <see cref="ReadPackages"/>: that reads every INF, and here only the names count.
    /// </summary>
    public static IReadOnlyList<(string PublishedName, string Folder)> Find(string originalName)
    {
        var found = new List<(string, string)>();
        foreach (string name in Directory.EnumerateFiles(InfFolder, "oem*.inf").Select(Path.GetFileName).OfType<string>().Where(IsPublishedName).Take(MaxPackages))
        {
            try
            {
                string storeInf = DriverBackup.DriverStoreInf(name);
                if (string.Equals(Path.GetFileName(storeInf), originalName, StringComparison.OrdinalIgnoreCase))
                {
                    found.Add((name, Path.GetDirectoryName(storeInf)!));
                }
            }
            catch (Win32Exception)
            {
                // A published INF without its package: nothing to find there.
            }
        }

        return found;
    }

    /// <summary>
    /// Removes one third-party package with <c>SetupUninstallOEMInfW</c>, flags 0. True when its published INF is gone
    /// afterwards. WHY no <c>SUOI_FORCEDELETE</c>: without it, Microsoft Learn says the INF is not removed when a
    /// device, present or not, was installed with it. Do not rely on that: on Windows 11 the call removed a package
    /// whose present device used it and uninstalled the device with it. The caller must check right before this call
    /// that no device uses the INF. WHY not <c>DiUninstallDriverW</c>: it also moves the devices that use the package
    /// to another driver, and a package that is still in use must stay. Needs an elevated process.
    /// </summary>
    /// <param name="error">Why the call failed, or null when it succeeded.</param>
    public static unsafe bool Remove(string publishedName, out string? error)
    {
        if (!IsPublishedName(publishedName))
        {
            throw new ArgumentException($"Not a published third-party INF name: '{publishedName}'", nameof(publishedName));
        }

        bool ok;
        int lastError;
        fixed (char* name = publishedName)
        {
            ok = PInvoke.SetupUninstallOEMInf(name, 0, null);
            lastError = Marshal.GetLastPInvokeError();
        }

        error = ok ? null : $"{new Win32Exception(lastError).Message} (0x{lastError:X8})";

        // WHY check the file too: the docs only say the INF "is not removed" when a device uses it, not that the
        // call then fails.
        return ok && !File.Exists(Path.Combine(InfFolder, publishedName));
    }

    /// <summary><c>oem&lt;N&gt;.inf</c>, the only names Windows gives third-party packages. Nothing else is touched.</summary>
    public static bool IsPublishedName(string? name) => name is not null && PublishedName().IsMatch(name);

    /// <summary>Bytes in the folder and below it, or null when it can't be read.</summary>
    private static long? FolderSize(string folder)
    {
        try
        {
            return new DirectoryInfo(folder)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^oem[0-9]{1,6}\.inf$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublishedName();
}
