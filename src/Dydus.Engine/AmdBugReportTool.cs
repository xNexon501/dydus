using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>
/// AMD's report window: a single program that the graphics driver starts after a driver crash. Seen on a PC with 26.12.1:
/// only AMD's full installer brings it, no driver package and no MSI knows the file, so moving it away is all there is to
/// do, and the driver then simply finds nothing to start. It goes into DYDUŚ's backup, and an undo puts it back.
/// </summary>
internal static class AmdBugReportTool
{
    private const string ProgramName = "AMDBugReportTool.exe";
    private const string ShortcutName = "AMD Bug Report Tool.lnk";

    private static string Program => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), ProgramName);

    private static string ShortcutFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "AMD Bug Report Tool");

    public static bool IsInstalled() => File.Exists(Program);

    /// <summary>Moves the program and its Start menu shortcut into the backup folder of a history entry.</summary>
    /// <exception cref="PackageVerificationException">The program is not signed by AMD, so it is not the one this is about.</exception>
    /// <exception cref="IOException">It could not be copied or deleted, for example because it is running.</exception>
    /// <exception cref="UnauthorizedAccessException">As <see cref="IOException"/>.</exception>
    public static void Remove(string entryId) =>
        Remove(Program, ShortcutFolder, SecureDirectory.Ensure(Path.Combine(DriverBackup.BackupFolder, entryId)).FullName, RequireAmd);

    /// <summary>Puts them back. A program that is there again (AMD's installer brought it) is left as it is.</summary>
    /// <exception cref="IOException">The saved copy is gone, or it could not be put back.</exception>
    /// <exception cref="PackageVerificationException">The saved copy is not signed by AMD.</exception>
    public static void Restore(string entryId) =>
        Restore(Program, ShortcutFolder, DriverBackup.OpenEntry(entryId)?.FullName ?? throw new IOException("the saved copy is gone"), RequireAmd);

    internal static void Remove(string program, string shortcutFolder, string backup, Action<string> requireSigner)
    {
        // WHY the copy is checked and not the original: it is what an undo puts back. A copy that differs never replaces a good program.
        string copy = Path.Combine(backup, ProgramName);
        File.Copy(program, copy);
        requireSigner(copy);
        string shortcut = Path.Combine(shortcutFolder, ShortcutName);
        bool hasShortcut = IsPlainFolder(shortcutFolder) && File.Exists(shortcut);
        if (hasShortcut)
        {
            File.Copy(shortcut, Path.Combine(backup, ShortcutName));
        }

        File.Delete(program);
        if (!hasShortcut)
        {
            return;
        }

        try
        {
            File.Delete(shortcut);

            // WHY only when empty: whatever else is in it is not known to be the tool's.
            if (!Directory.EnumerateFileSystemEntries(shortcutFolder).Any())
            {
                Directory.Delete(shortcutFolder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The program is gone, which is what the option is for; a shortcut left behind does no harm.
        }
    }

    internal static void Restore(string program, string shortcutFolder, string backup, Action<string> requireSigner)
    {
        if (File.Exists(program))
        {
            return;
        }

        string copy = Path.Combine(backup, ProgramName);
        if (!File.Exists(copy))
        {
            throw new IOException("the saved copy is gone");
        }

        // WHY checked again, though only admins can write there: it goes into Windows' own folder, and the driver starts it.
        // WHY held open: what is copied is what was checked.
        using var pin = new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read);
        requireSigner(copy);
        File.Copy(copy, program);
        string shortcut = Path.Combine(shortcutFolder, ShortcutName), savedShortcut = Path.Combine(backup, ShortcutName);
        if (!File.Exists(savedShortcut))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(shortcutFolder);
            if (IsPlainFolder(shortcutFolder) && !File.Exists(shortcut))
            {
                File.Copy(savedShortcut, shortcut);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The program is back; the driver starts it without the shortcut.
        }
    }

    private static bool IsPlainFolder(string path) => new DirectoryInfo(path) is { Exists: true } folder && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static void RequireAmd(string path)
    {
        var check = SignatureVerifier.VerifyFile(path, acceptRevocationOffline: true);
        string? problem = check.IsTrusted ? ExpectedSigner.Amd.Mismatch(check.Chain) : check.Describe();
        if (problem is not null)
        {
            throw new PackageVerificationException($"{Path.GetFileName(path)} was refused: {problem}");
        }
    }
}
