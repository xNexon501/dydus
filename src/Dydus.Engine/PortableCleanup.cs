using Dydus.Core;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// The portable app is one exe that .NET unpacks into <c>%TEMP%\.net</c> on its first start, about 160 MB per version.
/// .NET never removes old versions' folders, so DYDUŚ does, the portable and the installed form alike (after
/// "Install" in the portable app only the installed one runs).
/// </summary>
public static class PortableCleanup
{
    /// <summary>Added to a folder's name while it is deleted, so a delete cut short is finished next time.</summary>
    private const string DeletingSuffix = ".deleting";

    /// <summary>
    /// WHY: the .NET host unpacks into a working folder next to the copies and then renames it; a portable DYDUŚ
    /// starting right now must not lose it. Unpacking took well under a minute on the dev PC.
    /// </summary>
    private static readonly TimeSpan _minimumAge = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Deletes the unpacked copies of a portable DYDUŚ that are not in use, other than this app's own. The portable
    /// app looks where it was unpacked itself, the installed one in the default place, <c>%TEMP%\.net</c>.
    /// </summary>
    /// <returns>How many folders were deleted.</returns>
    /// <exception cref="UnauthorizedAccessException">The app could not act as the logged-on user; nothing was deleted.</exception>
    public static int Run()
    {
        var here = PortableExtraction.Locate(AppContext.BaseDirectory, Environment.ProcessPath);
        string root = here?.Root ?? Path.Combine(Path.GetTempPath(), ".net");
        if (!Directory.Exists(root))
        {
            return 0;
        }

        // WHY as the user: the folders are in the user's own profile. Deleting with the admin token would follow a
        // link the user (or malware running as the user) planted there into folders only an admin may change.
        int deleted = 0;
        ShellUser.Run(() => deleted = Clean(root, here));
        return deleted;
    }

    private static int Clean(string root, PortableExtraction? here)
    {
        int deleted = 0;
        var oldest = DateTime.UtcNow - _minimumAge;
        foreach (var app in Folders(new DirectoryInfo(root)).Where(a => PortableExtraction.IsAppFolder(a.Name)))
        {
            foreach (var copy in Folders(app))
            {
                if (!Same(copy, here?.Current)
                    && copy.CreationTimeUtc < oldest
                    && copy.LastWriteTimeUtc < oldest
                    && TryDelete(copy))
                {
                    deleted++;
                }
            }

            if (!Same(app, here?.AppFolder))
            {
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
        }

        return deleted;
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
