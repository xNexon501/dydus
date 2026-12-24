using System.ComponentModel;
using System.Runtime.InteropServices;
using Dydus.Core.Hardware;
using Windows.Win32;

namespace Dydus.Windows;

/// <summary>
/// Copies a device's current driver package out of the DriverStore before it is replaced, into an admin-only folder
/// (<c>%ProgramData%\DYDUŚ\backup\&lt;entry&gt;</c>). WHY copy when Windows keeps old packages in the DriverStore:
/// cleanup tools (and <c>pnputil /delete-driver</c>) remove them, and a rollback must not depend on that.
/// </summary>
public static unsafe class DriverBackup
{
    public const string BackupFolder = "backup";

    /// <summary>Full path of the backup root (<c>%ProgramData%\DYDUŚ\backup</c>).</summary>
    public static string Root => Path.Combine(SecureDirectory.Root, BackupFolder);

    /// <summary>
    /// Copies the package of the device's current driver into <c>backup\<paramref name="entryId"/></c> and returns
    /// that folder name, or null for an inbox driver (not an <c>oem*.inf</c>: it ships with Windows and stays).
    /// </summary>
    public static string? Backup(Device device, string entryId)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrEmpty(entryId);
        if (device.DriverUnread)
        {
            throw new IOException("Windows does not say which driver the device has, so it can't be saved");
        }

        if (device.Driver?.InfPath is not { } inf || !inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        Save(Path.GetDirectoryName(DriverStoreInf(inf))!, entryId);
        return entryId;
    }

    /// <summary>Copies a driver package's folder into <c>backup\<paramref name="entryId"/></c>.</summary>
    /// <exception cref="IOException">The backup folder is not empty, or the copy failed.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder can't be trusted.</exception>
    public static void Save(string source, string entryId)
    {
        ArgumentException.ThrowIfNullOrEmpty(source);
        ArgumentException.ThrowIfNullOrEmpty(entryId);
        var target = SecureDirectory.Ensure(Path.Combine(BackupFolder, entryId));
        if (Directory.EnumerateFileSystemEntries(target.FullName).Any())
        {
            throw new IOException($"Backup folder is not empty: {target.FullName}");
        }

        CopyTree(source, target.FullName);
    }

    /// <summary>Whether the backup folder of a history entry is there. Only a look: <see cref="OpenEntry"/> checks who could change it.</summary>
    public static bool Exists(string entryFolder) => Directory.Exists(Path.Combine(Root, entryFolder));

    /// <summary>Deletes the backup folder of a history entry that was not needed. One that is not there is fine.</summary>
    /// <exception cref="IOException">A file could not be deleted.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder can't be trusted.</exception>
    public static void Delete(string entryFolder) => OpenEntry(entryFolder)?.Delete(recursive: true);

    /// <summary>The DriverStore copy of a published INF (<c>oem23.inf</c> -> <c>...\FileRepository\dal.inf_amd64_...\dal.inf</c>).</summary>
    public static string DriverStoreInf(string publishedInf)
    {
        ArgumentException.ThrowIfNullOrEmpty(publishedInf);
        // The docs give MAX_PATH as the longest path this returns.
        Span<char> buffer = stackalloc char[260];
        uint required = 0;
        fixed (char* pName = publishedInf)
        fixed (char* pBuffer = buffer)
        {
            if (!PInvoke.SetupGetInfDriverStoreLocation(pName, null, null, pBuffer, (uint)buffer.Length, &required))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError(), $"DriverStore location of {publishedInf} not found");
            }
        }

        return new string(buffer[..buffer.IndexOf('\0')]);
    }

    /// <summary>
    /// The backup folder of one history entry, checked like every DYDUŚ folder (admin-only, not a link), or
    /// null when it doesn't exist. WHY the name check: the name is read from the history file, and a path in it
    /// would point an elevated rollback at a folder anyone could fill.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">Not a plain folder name, or the folder is not admin-only.</exception>
    public static DirectoryInfo? OpenEntry(string entryFolder)
    {
        ArgumentException.ThrowIfNullOrEmpty(entryFolder);
        if (entryFolder is "." or ".." || entryFolder.Trim() != entryFolder || entryFolder.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new UnauthorizedAccessException($"Not a backup folder name: '{entryFolder}'");
        }

        return Directory.Exists(Path.Combine(Root, entryFolder))
            ? SecureDirectory.Ensure(Path.Combine(BackupFolder, entryFolder))
            : null;
    }

    private static void CopyTree(string source, string target)
    {
        foreach (string dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        }

        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: false);
        }
    }
}
