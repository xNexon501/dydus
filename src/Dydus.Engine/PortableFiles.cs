using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// The portable app is one exe. Its .NET code runs from inside it, but Windows loads WinUI's own files (about 45, all
/// signed by Microsoft) only from a folder, so the exe carries them as a ZIP and unpacks them on its first start.
/// WHY not .NET's own unpacking: it writes all of the more than 400 files into <c>%TEMP%</c>. A freshly installed
/// Windows 11 has each one checked by Smart App Control (measured: 25 s and more until the window, 5 s this way), and
/// any program of the user could change them there before the app loads them with administrator rights.
/// </summary>
public static class PortableFiles
{
    /// <summary>The ZIP inside the portable exe (Dydus.App.csproj); no other form has it.</summary>
    public const string ResourceName = "portable-files.zip";

    /// <summary>Under the admin-only <see cref="SecureDirectory.Root"/>: one folder per version.</summary>
    internal const string FolderName = "app";

    /// <summary>
    /// A file in the folder, open for as long as this app runs. WHY: Windows lets a folder be renamed and emptied while
    /// libraries in it are loaded. An open file prevents that, so another version's cleanup leaves this one alone.
    /// </summary>
    private static FileStream? _inUse;

    /// <summary>Where the portable app's files are; null when this is not the portable app.</summary>
    public static string? Folder { get; private set; }

    /// <summary>The folder with the app's own files, such as its icon.</summary>
    public static string AppFolder => Folder ?? AppContext.BaseDirectory;

    /// <summary>
    /// In the portable app: unpacks what is missing and makes Windows load it from there. Does nothing in the other
    /// forms. Has to run before anything of the Windows App SDK is used.
    /// </summary>
    /// <exception cref="IOException">The files could not be written, e.g. the disk is full.</exception>
    /// <exception cref="UnauthorizedAccessException">The folder is not DYDUŚ's own, or others can change it.</exception>
    public static void Start(Assembly app)
    {
        ArgumentNullException.ThrowIfNull(app);
        using var files = app.GetManifestResourceStream(ResourceName);
        if (files is null)
        {
            return;
        }

        // The module's version ID comes from the compiled content, the ZIP included: another build, another folder.
        string folder = FirstAccepted(app.ManifestModule.ModuleVersionId.ToString("N"), name => SecureDirectory.Ensure(Path.Combine(FolderName, name)).FullName);
        _inUse = Hold(folder);
        Unpack(files, folder);
        LoadFrom(folder);
        Folder = folder;
    }

    /// <summary>
    /// The version's folder, or the next one with a number when it is refused. WHY not repaired like the logs' folder: whoever was
    /// let into it (Explorer's "Continue" is enough) could have changed the libraries, and this app loads them with
    /// administrator rights. WHY not refused for good: looking into a folder must not stop the app from starting.
    /// </summary>
    internal static string FirstAccepted(string version, Func<string, string> ensure)
    {
        const int tries = 10;
        for (int i = 1; ; i++)
        {
            try
            {
                return ensure(i == 1 ? version : string.Create(CultureInfo.InvariantCulture, $"{version}-{i}"));
            }
            catch (UnauthorizedAccessException) when (i < tries)
            {
                // The next one.
            }
        }
    }

    internal static FileStream Hold(string folder) =>
        new(Path.Combine(folder, "in-use"), FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite);

    /// <summary>
    /// Writes every file of the ZIP that is not in <paramref name="folder"/> yet, or not with its full length (an antivirus
    /// took it away, or the disk was full the last time).
    /// </summary>
    /// <exception cref="IOException">A file could not be written, or its name leads out of the folder.</exception>
    internal static void Unpack(Stream zip, string folder)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries.Where(e => e.Name.Length > 0))
        {
            // WHY checked, though the ZIP is our own and inside the exe: the app writes here with administrator rights.
            string path = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, StringComparison.Ordinal))
            {
                throw new IOException($"'{entry.FullName}' leads out of the folder");
            }

            if (IsComplete(path, entry.Length))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            // WHY under another name first: a file is there under its own name only when it is whole, also when the PC
            // loses power, and a second DYDUŚ starting at the same moment never loads half a file.
            string part = $"{path}.{Guid.NewGuid():N}.part";
            try
            {
                using (var from = entry.Open())
                using (var to = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    from.CopyTo(to);
                    to.Flush(flushToDisk: true);
                }

                File.Move(part, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                TryDelete(part);

                // Another DYDUŚ that started at the same moment put it there and may have it loaded by now.
                if (!IsComplete(path, entry.Length))
                {
                    throw;
                }
            }
        }
    }

    private static bool IsComplete(string path, long length) => new FileInfo(path) is { Exists: true } file && file.Length == length;

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Goes with the folder when a newer version cleans up.
        }
    }

    private static void LoadFrom(string folder)
    {
        // What the Windows App SDK's own start code does in a single-file app, there with the folder .NET unpacked into
        // (UndockedRegFreeWinRT-AutoInitializer.cs; left out of the portable build). The exe's manifest and the resource
        // loader read the folder; the process ID says that it is meant for this process and not for one it starts.
        Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY", folder + Path.DirectorySeparatorChar);
        Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY_PID", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

        // From here on Windows finds WinUI's classes.
        NativeLibrary.Load(Path.Combine(folder, "Microsoft.WindowsAppRuntime.dll"));
    }
}
