using Dydus.Core;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// Deletes what portable versions of DYDUŚ left: the files a newer version replaced (<see cref="PortableFiles"/>, about
/// 50 MB each), and the folders in <c>%TEMP%\.net</c> that .NET unpacked the versions up to 0.6.1 into, about 160 MB each.
/// The portable and the installed form do it alike (after "Install" in the portable app only the installed one runs).
/// </summary>
public static class PortableCleanup
{
    /// <summary>Added to a folder's name while it is deleted, so a delete cut short is finished next time.</summary>
    private const string DeletingSuffix = ".deleting";

    /// <summary>WHY: a portable DYDUŚ that is starting right now, still unpacking, must not lose its folder.</summary>
    private static readonly TimeSpan _minimumAge = TimeSpan.FromMinutes(10);

    /// <summary>Deletes every copy that is not in use, other than this app's own.</summary>
    /// <returns>How many folders were deleted.</returns>
    /// <exception cref="UnauthorizedAccessException">The app could not act as the logged-on user.</exception>
    public static int Run()
    {
        int deleted = 0;
        try
        {
            if (Directory.Exists(Path.Combine(SecureDirectory.Root, PortableFiles.FolderName)))
            {
                // WHY only what nobody else can change: in a folder someone was let into, a subfolder could turn into a link
                // while it is deleted, and the administrator rights would delete the link's target. Such a folder stays.
                deleted = DeleteCopies(SecureDirectory.Ensure(PortableFiles.FolderName), PortableFiles.Folder, SecureDirectory.IsAdminOnly);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Refused; the copies in the user's folder are still cleaned.
        }

        string unpacked = Path.Combine(Path.GetTempPath(), ".net");
        if (Directory.Exists(unpacked))
        {
            // WHY as the user: the folders are in the user's own profile. Deleting with the admin token would follow a
            // link the user (or malware running as the user) planted there into folders only an admin may change.
            ShellUser.Run(() => deleted += CleanUnpacked(unpacked));
        }

        return deleted;
    }

    private static int CleanUnpacked(string root)
    {
        int deleted = 0;
        foreach (var app in Folders(new DirectoryInfo(root)).Where(a => PortableExtraction.IsAppFolder(a.Name)))
        {
            deleted += DeleteCopies(app, except: null, _ => true);
            try
            {
                // Not recursive: only an app folder left empty goes.
                app.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not empty (a copy in use or too new), or refused; the other folders are still cleaned.
            }
        }

        return deleted;
    }

    /// <summary>Deletes the folders in <paramref name="parent"/> that are old enough, allowed and not in use.</summary>
    /// <param name="minimumAge">How old; null means the age for copies of the portable app.</param>
    internal static int DeleteCopies(DirectoryInfo parent, string? except, Func<DirectoryInfo, bool> allowed, TimeSpan? minimumAge = null)
    {
        var oldest = DateTime.UtcNow - (minimumAge ?? _minimumAge);
        return Folders(parent).Count(copy => !Same(copy, except)
            && copy.CreationTimeUtc < oldest
            && copy.LastWriteTimeUtc < oldest
            && allowed(copy)
            && TryDelete(copy));
    }

    private static bool Same(DirectoryInfo folder, string? path) =>
        path is not null && folder.FullName.TrimEnd('\\').Equals(path, StringComparison.OrdinalIgnoreCase);

    /// <summary>The subfolders, without links (a link is never followed or deleted here).</summary>
    private static IEnumerable<DirectoryInfo> Folders(DirectoryInfo parent)
    {
        try
        {
            return parent.GetDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool TryDelete(DirectoryInfo copy)
    {
        string aside = copy.Name.EndsWith(DeletingSuffix, StringComparison.OrdinalIgnoreCase) ? copy.FullName : copy.FullName + DeletingSuffix;
        try
        {
            // WHY renamed first: Windows refuses to rename a folder while a file in it is open (seen: a running
            // single-file app's folder), so a copy another DYDUŚ is running from is left whole instead of half deleted.
            if (aside != copy.FullName)
            {
                copy.MoveTo(aside);
            }

            // Learn (Directory.Delete): it "does not recurse through" a reparse point; a link inside is removed, not
            // its target.
            Directory.Delete(aside, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
