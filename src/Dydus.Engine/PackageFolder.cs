using System.Globalization;
using System.Security.Cryptography;
using Dydus.Core.Offline;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>
/// The drive gave back other data than it got (<see cref="PackageFolder.ReadBack"/>). WHY its own type: it is no reason to try again,
/// but to use another drive, and the app says so in the user's language.
/// </summary>
public sealed class DriveReadBackException(string file)
    : IOException($"{file} reads back differently than it was written; the drive may be damaged, use another one");

/// <summary>
/// Driver packages in a folder the user picked (a USB stick, another drive): copied into it with their hashes, and back
/// out of it into the admin-only work folder with the hashes checked.
/// <para>
/// WHY every write runs as the logged-on user (<see cref="ShellUser.RunForChosenFile(Action)"/>): the folder may be
/// anywhere, and an elevated process writing or deleting there would follow any link someone planted. Reads run with
/// the process's own rights and everything read is verified before it is used.
/// </para>
/// </summary>
internal static class PackageFolder
{
    /// <summary>How far a package is written, or, after that, read back.</summary>
    internal readonly record struct WriteProgress(long Done, long All, bool ReadingBack);

    /// <summary>Starts the folder name of a network adapter's driver, the one Windows' setup may ask for.</summary>
    internal const string NetworkLabel = "Network";

    /// <summary>Starts the folder name of a graphics card's driver.</summary>
    internal const string GraphicsLabel = "Graphics";

    /// <summary>A validated '/'-separated relative path under <paramref name="root"/>.</summary>
    internal static string PathIn(string root, string relative) =>
        Path.Combine([root, .. relative.Split('/')]);

    /// <summary>Every file below <paramref name="packageDir"/>, with its path relative to that folder.</summary>
    /// <param name="skip">File names to leave out; null for none.</param>
    /// <exception cref="PackageVerificationException">A name can't be kept in the folder, or there are too many files.</exception>
    internal static List<(string Source, string Relative)> ListFiles(string packageDir, Func<string, bool>? skip = null)
    {
        // WHY no links: a package's folder was filled from a package, and a link there would copy something else.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        var files = new List<(string, string)>();
        foreach (string file in Directory.EnumerateFiles(packageDir, "*", options))
        {
            if (skip?.Invoke(Path.GetFileName(file)) == true)
            {
                continue;
            }

            string relative = Path.GetRelativePath(packageDir, file).Replace('\\', '/');
            if (!OfflineManifestSerializer.IsSafeRelativePath(relative))
            {
                throw new PackageVerificationException($"The package holds a file name DYDUŚ can't keep in the folder: {relative}");
            }

            files.Add((file, relative));
        }

        if (files.Count > OfflineManifestSerializer.MaxFilesPerPackage)
        {
            throw new PackageVerificationException($"The package has {files.Count} files, more than the {OfflineManifestSerializer.MaxFilesPerPackage} the folder may hold.");
        }

        return files;
    }

    /// <summary>
    /// Refuses a package with a file the manifest may not list (its name, path or size). WHY before anything is written: the reader refuses the
    /// whole manifest for one such name, which would cost the user every package in the folder.
    /// </summary>
    /// <exception cref="PackageVerificationException">A file name is not allowed.</exception>
    internal static void RequireSafeNames(string relativeFolder, IReadOnlyList<(string Source, string Relative)> files)
    {
        if (files.FirstOrDefault(f => !OfflineManifestSerializer.IsSafePackageFile(relativeFolder, f.Relative)) is { Relative: { } bad })
        {
            throw new PackageVerificationException($"The package holds a file name DYDUŚ can't keep in the folder: {bad}");
        }

        if (files.FirstOrDefault(f => new FileInfo(f.Source).Length > OfflineManifestSerializer.MaxFileBytes) is { Relative: { } big })
        {
            throw new PackageVerificationException($"The package holds a file larger than 4 GB: {big}");
        }
    }

    /// <summary>
    /// Copies a package's files into the new folder <paramref name="relativeFolder"/> under <paramref name="folder"/>,
    /// hashing each as it goes, and reads the copy back once. A copy that fails halfway is removed again.
    /// </summary>
    /// <param name="progress">Gets the bytes done of all, first for the copy and then for the read back; see <see cref="WriteProgress"/>.</param>
    /// <param name="readBackNow">False when the caller calls <see cref="ReadBack"/> itself, once everything is written.</param>
    /// <param name="readBack">For tests; null = <see cref="UncachedFile"/>.</param>
    /// <exception cref="IOException">A file could not be written, or reads back differently.</exception>
    internal static List<OfflineFile> Write(
        string folder,
        string relativeFolder,
        IReadOnlyList<(string Source, string Relative)> files,
        CancellationToken ct,
        Action<WriteProgress>? progress = null,
        bool readBackNow = true,
        Func<string, (string Sha256, long Bytes)>? readBack = null)
    {
        RequireSafeNames(relativeFolder, files);
        string target = PathIn(folder, relativeFolder);
        var written = new List<OfflineFile>(files.Count);
        long all = progress is null ? 0 : files.Sum(f => new FileInfo(f.Source).Length);
        long before = 0;
        try
        {
            ShellUser.RunForChosenFile(() => Directory.CreateDirectory(target));
            foreach (var (source, relative) in files)
            {
                ct.ThrowIfCancellationRequested();
                string destination = PathIn(target, relative);
                using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var output = ShellUser.RunForChosenFile(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    return new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                });
                var (hash, bytes) = CopyHashing(input, output, long.MaxValue, done => progress?.Invoke(new(before + done, all, ReadingBack: false)), ct);
                before += bytes;

                // WHY: what Windows still holds in memory is not on the stick yet, and the stick is what gets read back.
                output.Flush(flushToDisk: true);
                written.Add(new OfflineFile(relative, hash, bytes));
            }

            if (readBackNow)
            {
                ReadBack(folder, relativeFolder, written, ct, progress, readBack);
            }
        }
        catch
        {
            TryDelete(target);
            throw;
        }

        return written;
    }

    /// <summary>
    /// Reads a written package past Windows' cache and compares it with what was written. WHY at all: a worn-out or fake stick takes
    /// everything and gives something else back, and the user would find out after the reinstall, when the drivers are gone from the PC.
    /// </summary>
    /// <param name="readBack">For tests; null = <see cref="UncachedFile"/>.</param>
    /// <exception cref="DriveReadBackException">A file reads back differently.</exception>
    /// <exception cref="IOException">A file can't be read.</exception>
    internal static void ReadBack(
        string folder,
        string relativeFolder,
        IReadOnlyList<OfflineFile> files,
        CancellationToken ct,
        Action<WriteProgress>? progress = null,
        Func<string, (string Sha256, long Bytes)>? readBack = null)
    {
        long all = files.Sum(f => f.Bytes);
        long before = 0;
        readBack ??= path => UncachedFile.Hash(ShellUser.RunForChosenFile(() => UncachedFile.Open(path)), ct, done => progress?.Invoke(new(before + done, all, ReadingBack: true)));
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            if (readBack(PathIn(PathIn(folder, relativeFolder), file.Path)) != (file.Sha256, file.Bytes))
            {
                throw new DriveReadBackException(file.Path);
            }

            before += file.Bytes;
        }
    }

    /// <summary>
    /// Copies a package from the folder into <paramref name="target"/> (admin-only). Each file must have the size and
    /// SHA-256 the manifest lists. WHY copied first: the stick could be changed or pulled out while the package is
    /// verified and installed; the copy can't.
    /// </summary>
    /// <param name="mismatch">What a file that differs is not, and what to do, for the error message.</param>
    /// <param name="copied">Gets the bytes copied so far, of all.</param>
    /// <returns>The bytes copied.</returns>
    /// <exception cref="PackageVerificationException">A file differs from the manifest.</exception>
    internal static long Read(string folder, string relativeFolder, IReadOnlyList<OfflineFile> files, string target, string mismatch, CancellationToken ct, Action<long, long>? copied = null)
    {
        Directory.CreateDirectory(target);
        long all = files.Sum(f => f.Bytes);
        long total = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            string from = PathIn(PathIn(folder, relativeFolder), file.Path);
            string to = PathIn(target, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                // WHY a limit of the listed size + 1: a bigger file is wrong anyway, and copying stops there.
                var (hash, bytes) = CopyHashing(input, output, file.Bytes + 1, done => copied?.Invoke(total + done, all), ct);
                if (bytes != file.Bytes || hash != file.Sha256)
                {
                    throw new PackageVerificationException($"{relativeFolder}/{file.Path} {mismatch}");
                }
            }

            total += file.Bytes;
        }

        return total;
    }

    /// <exception cref="IOException">Clearly not enough free space.</exception>
    internal static void RequireFreeSpace(string folder, long needed)
    {
        long free;
        try
        {
            free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // A network share or a drive Windows can't describe: the copy itself will tell.
            return;
        }

        if (free < needed)
        {
            throw new IOException(string.Create(CultureInfo.InvariantCulture,
                $"not enough free space on the drive: {needed / (1024 * 1024) + 1} MB are needed, {free / (1024 * 1024)} MB are free"));
        }
    }

    /// <summary>Deletes a folder this run made. False when it (or a part of it) is still there.</summary>
    internal static bool TryDelete(string target)
    {
        try
        {
            ShellUser.RunForChosenFile(() =>
            {
                if (Directory.Exists(target))
                {
                    // A link inside is removed as a link, its target stays (and the user's own rights apply anyway).
                    Directory.Delete(target, recursive: true);
                }
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Passes on only every new percent. WHY: a file of 1 GB has a thousand steps, and nobody sees them.</summary>
    internal static Action<long, long> ByPercent(Action<long, long> report)
    {
        long last = -1;
        return (done, all) =>
        {
            long percent = all > 0 ? done * 100 / all : 100;
            if (percent != last)
            {
                last = percent;
                report(done, all);
            }
        };
    }

    private static (string Sha256, long Bytes) CopyHashing(Stream input, Stream output, long limit, Action<long> copied, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1024 * 1024];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            total += read;
            if (total > limit)
            {
                break;
            }

            sha.AppendData(buffer, 0, read);
            output.Write(buffer, 0, read);
            copied(total);
        }

        return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
    }
}
