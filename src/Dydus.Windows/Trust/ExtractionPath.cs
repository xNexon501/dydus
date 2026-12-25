namespace Dydus.Windows.Trust;

/// <summary>Turns a file name from a downloaded archive into a path inside the extraction folder, or refuses it.</summary>
internal static class ExtractionPath
{
    /// <summary>
    /// DOS device names. WHY: Win32 opens the device instead of a file for such a name in any folder (on Windows 10
    /// also with an extension, e.g. <c>nul.inf</c>), so writing "a file" called COM1 would write to a serial port.
    /// </summary>
    private static readonly HashSet<string> _deviceNames = new(
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
         .. Enumerable.Range(0, 10).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" }),
         "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Checks <paramref name="nameInArchive"/> and returns the full target path under <paramref name="root"/>
    /// (a full path ending with a separator), or null with a reason. No absolute paths, no <c>..</c>, no drive or
    /// stream syntax, no empty or dot-only parts, no trailing dots or spaces (Windows drops them, so two names
    /// could end up as one file), no device names, and the result must stay inside the folder and under MAX_PATH.
    /// </summary>
    public static string? Resolve(string root, string nameInArchive, out string? reason)
    {
        reason = null;
        string[] parts = nameInArchive.Split('\\', '/');
        if (nameInArchive.Length == 0
            || Path.IsPathRooted(nameInArchive)
            || nameInArchive.Contains(':', StringComparison.Ordinal)
            || parts.Any(p => p.Length == 0 || p.Trim('.', ' ').Length == 0 || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p != p.TrimEnd('.', ' ')
                || _deviceNames.Contains(p.Split('.')[0].TrimEnd(' '))))
        {
            reason = $"unsafe file name in the package: '{nameInArchive}'";
            return null;
        }

        string full = Path.GetFullPath(Path.Combine([root, .. parts]));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length >= 260)
        {
            reason = $"file name leaves the package folder or is too long: '{nameInArchive}'";
            return null;
        }

        return full;
    }

    /// <summary>
    /// After extracting into <paramref name="root"/>: every file there must be one we approved (paths relative to
    /// root), each approved file must be there, and nothing may be a link. Catches anything that ended up somewhere
    /// else than planned, and anything added to the folder while we wrote it.
    /// </summary>
    /// <exception cref="PackageVerificationException">The folder doesn't match.</exception>
    public static void CheckOnDisk(string root, IReadOnlySet<string> approved, string packageName)
    {
        var onDisk = Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).ToList();
        foreach (string entry in onDisk)
        {
            if (File.GetAttributes(entry).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new PackageVerificationException($"Extracted package contains a link: {entry}");
            }
        }

        var files = onDisk.Where(File.Exists).Select(f => f[root.Length..]).ToList();
        if (files.Count != approved.Count || files.Any(f => !approved.Contains(f)))
        {
            throw new PackageVerificationException($"Extracted files of {packageName} differ from the package's file list.");
        }
    }
}
