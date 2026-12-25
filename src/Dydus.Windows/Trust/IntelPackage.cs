using System.Buffers.Binary;
using System.ComponentModel;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace Dydus.Windows.Trust;

/// <summary>
/// Takes the drivers out of Intel's Wi-Fi and Bluetooth packages without running anything of theirs. Run it only on a file that
/// already passed WinVerifyTrust and the expected signer check and is held open so nobody can change it: Authenticode covers the
/// appended files, so that check covers them too.
/// <para>
/// Intel doesn't document the format. Seen the same on eight packages from 22.200 (2023) to 24.90 (2026): after the last section a number (0x1337),
/// the count of files, then per file its name (520 bytes, UTF-16) and size (4 bytes), then the files one after another.
/// Bluetooth: one of them is an MSI package with the drivers in its cabinet. Wi-Fi: one is a WiX bundle, whose section
/// <c>.wixburn</c> says where its cabinets are (WiX' own sources, BurnCommon.cs); the first one names the files, the second one holds them.
/// </para>
/// </summary>
public static class IntelPackage
{
    private const uint Magic = 0x1337;
    private const int NameBytes = 520;
    private const int EntryBytes = NameBytes + 4;

    /// <summary>The packages seen have 2 to 29 files.</summary>
    private const int MaxEntries = 200;

    private const uint BundleMagic = 0x00F14300;
    private const uint BundleVersion = 2;

    /// <summary>Up to and with the sizes of the two cabinets.</summary>
    private const int BundleHeaderBytes = 56;

    /// <summary>The manifest was 29 KB.</summary>
    private const long MaxManifestCharacters = 4L << 20;

    /// <summary>The whole packages have about 70 MB, unpacked about 180 MB.</summary>
    private const long MaxCabinetBytes = 1L << 30;

    /// <summary>
    /// Extracts the driver folders of a package (every folder with an INF, and what is below it) into
    /// <paramref name="targetDirectory"/>, an existing empty folder, and returns the files as paths relative to it. Programs, language files and
    /// Windows updates in the package are left out.
    /// </summary>
    /// <param name="workDirectory">A folder for the parts in between, not below the target. What is put there is deleted again.</param>
    /// <exception cref="PackageVerificationException">Not a package we know, a bad name, a limit exceeded, or the data is broken.</exception>
    /// <exception cref="IOException">Writing the output failed (e.g. the disk is full): a local problem, not the package's.</exception>
    /// <exception cref="UnauthorizedAccessException">Writing the output was denied.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static IReadOnlyList<string> ExtractDrivers(FileStream installer, string targetDirectory, string workDirectory, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(installer);
        ArgumentException.ThrowIfNullOrEmpty(workDirectory);
        string name = Path.GetFileName(installer.Name);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory)) + Path.DirectorySeparatorChar;
        if (Directory.EnumerateFileSystemEntries(root).Any())
        {
            throw new PackageVerificationException($"Extraction folder is not empty: {root}");
        }

        string work = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(workDirectory), $"intel-{Guid.NewGuid():N}")).FullName;
        try
        {
            var file = installer.SafeFileHandle;
            var entries = Entries(file);

            // WHY the MSI first: the Bluetooth packages also have a WirelessSetup.exe, which only starts the MSI.
            var (from, files) = entries.Where(e => e.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } packages
                ? packages.Count == 1 ? UnpackMsi(file, packages[0], work, ct) : throw new PackageVerificationException($"{name} holds {packages.Count} MSI packages.")
                : entries.Where(e => e.Name.Equals("WirelessSetup.exe", StringComparison.OrdinalIgnoreCase)).ToList() is [var bundle]
                    ? UnpackBundle(file, bundle, work, ct)
                    : throw new PackageVerificationException($"{name} holds no drivers DYDUŚ can find.");
            var moved = MoveDrivers(from, files, root, name, ct);
            ExtractionPath.CheckOnDisk(root, moved, name);
            return [.. moved.Order(StringComparer.OrdinalIgnoreCase)];
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidDataException or XmlException)
        {
            // WHY one type: broken data in any of the layers means the same, the package can't be used.
            throw new PackageVerificationException($"Could not extract {name}: {ex.Message}", ex);
        }
        finally
        {
            DeleteWork(work);
        }
    }

    /// <summary>Never fails the package: the run's whole work folder is deleted at the end anyway.</summary>
    private static void DeleteWork(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record Entry(string Name, long Offset, long Size);

    /// <summary>The files Intel appended to its program. Internal for tests through <see cref="ExtractDrivers"/> only.</summary>
    private static List<Entry> Entries(SafeFileHandle file)
    {
        var (start, end, _) = SelfExtractingArchive.Overlay(file);
        Span<byte> header = stackalloc byte[8];
        SelfExtractingArchive.ReadExactly(file, header, start, end);
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || count is 0 or > MaxEntries)
        {
            throw new PackageVerificationException("The package is not packed the way Intel's Wi-Fi and Bluetooth packages are.");
        }

        byte[] table = new byte[count * EntryBytes];
        SelfExtractingArchive.ReadExactly(file, table, start + header.Length, end);
        long at = start + header.Length + table.Length;
        var entries = new List<Entry>((int)count);
        for (int i = 0; i < count; i++)
        {
            var row = table.AsSpan(i * EntryBytes, EntryBytes);

            // WHY cut at the first null: Intel's packer leaves its own memory in the rest of the name's place.
            string name = Encoding.Unicode.GetString(row[..NameBytes]);
            name = name[..(name.IndexOf('\0', StringComparison.Ordinal) is var stop and >= 0 ? stop : name.Length)];
            long size = BinaryPrimitives.ReadUInt32LittleEndian(row[NameBytes..]);
            if (at + size > end)
            {
                throw new PackageVerificationException("The package's files run past the installer's signature.");
            }

            entries.Add(new Entry(name, at, size));
            at += size;
        }

        return entries;
    }

    /// <summary>The folder the files were unpacked into, and where each one belongs in the package (its name in the folder, its path).</summary>
    private static (string Folder, IReadOnlyList<(string File, string Path)> Files) UnpackMsi(SafeFileHandle file, Entry entry, string work, CancellationToken ct)
    {
        string msi = Path.Combine(work, "package.msi");
        Copy(file, entry.Offset, entry.Size, msi, ct);
        string cabinet = Path.Combine(work, "package.cab");
        Msi.SaveCabinet(msi, cabinet, MaxCabinetBytes);
        var files = Msi.ReadFiles(msi);
        return (Unpack(cabinet, work, ct), [.. files.Select(f => (f.Key, f.Path))]);
    }

    private static (string Folder, IReadOnlyList<(string File, string Path)> Files) UnpackBundle(SafeFileHandle file, Entry entry, string work, CancellationToken ct)
    {
        long end = entry.Offset + entry.Size;
        var section = PeHeaders.Read(file, entry.Offset, end).Sections.FirstOrDefault(s => s.Name == ".wixburn")
            ?? throw new PackageVerificationException("The package's setup program is not a WiX bundle.");
        Span<byte> header = stackalloc byte[BundleHeaderBytes];
        SelfExtractingArchive.ReadExactly(file, header, section.Offset, end);
        uint Value(ReadOnlySpan<byte> from, int at) => BinaryPrimitives.ReadUInt32LittleEndian(from[at..]);

        // Magic 0, version 4, size of the program 24, its first signature 32 (place) and 36 (size), kind of the containers 40 (1 = cabinet),
        // their count 44, then their sizes.
        if (Value(header, 0) != BundleMagic || Value(header, 4) != BundleVersion || Value(header, 40) != 1 || Value(header, 44) != 2)
        {
            throw new PackageVerificationException("The package's setup program is a WiX bundle DYDUŚ does not know.");
        }

        long first = entry.Offset + Value(header, 24);
        long firstSize = Value(header, 48);

        // WHY after the signature: WiX signs the program with its first cabinet and only then appends the second one.
        long second = Value(header, 32) is > 0 and var signature ? entry.Offset + signature + Value(header, 36) : first + firstSize;
        long secondSize = Value(header, 52);
        if (first + firstSize > end || second + secondSize > end)
        {
            throw new PackageVerificationException("The package's setup program names files outside itself.");
        }

        string manifest = Path.Combine(work, "manifest.cab");
        Copy(file, first, firstSize, manifest, ct);

        // WHY "0": WiX gives the manifest this name in every bundle.
        string described = Directory.CreateDirectory(Path.Combine(work, "manifest")).FullName;
        if (CabinetExtractor.ExtractSome(manifest, described, n => n == "0", MaxManifestCharacters, ct, out _) is not [var only])
        {
            throw new PackageVerificationException("The package's setup program has no manifest.");
        }

        var files = Payloads(Path.Combine(described, only));
        string cabinet = Path.Combine(work, "package.cab");
        Copy(file, second, secondSize, cabinet, ct);
        return (Unpack(cabinet, work, ct), files);
    }

    /// <summary>The files a bundle's manifest lists in its second cabinet. WHY by local name: the namespace differs between WiX 3 and 4 and later.</summary>
    private static List<(string File, string Path)> Payloads(string manifest)
    {
        using var reader = XmlReader.Create(manifest, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxManifestCharacters,
        });
        return [.. XDocument.Load(reader).Root!.Elements()
            .Where(e => e.Name.LocalName == "Payload" && (string?)e.Attribute("Container") == "WixAttachedContainer")
            .Select(e => ((string?)e.Attribute("SourcePath") ?? "", (string?)e.Attribute("FilePath") ?? ""))
            .Where(f => f.Item1.Length > 0 && f.Item2.Length > 0)];
    }

    private static string Unpack(string cabinet, string work, CancellationToken ct)
    {
        string folder = Directory.CreateDirectory(Path.Combine(work, "files")).FullName;
        CabinetExtractor.ExtractSome(cabinet, folder, _ => true, MaxCabinetBytes, ct, out _);
        return folder;
    }

    /// <summary>Moves the files of every folder with an INF, and of the folders below it, to their place under <paramref name="root"/>.</summary>
    private static HashSet<string> MoveDrivers(string from, IReadOnlyList<(string File, string Path)> files, string root, string package, CancellationToken ct)
    {
        var folders = files.Where(f => f.Path.EndsWith(".inf", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path.GetDirectoryName(f.Path) ?? "") + "\\")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // WHY not one in the package's own top folder: everything else would count as part of that driver.
        folders.Remove("\\");
        if (folders.Count == 0)
        {
            throw new PackageVerificationException($"{package} has no driver.");
        }

        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, path) in files.Where(f => folders.Any(d => f.Path.StartsWith(d, StringComparison.OrdinalIgnoreCase))))
        {
            ct.ThrowIfCancellationRequested();
            string target = ExtractionPath.Resolve(root, path, out string? reason) ?? throw new PackageVerificationException(reason!);
            string source = ExtractionPath.Resolve(from + "\\", file, out reason) ?? throw new PackageVerificationException(reason!);
            if (!File.Exists(source))
            {
                throw new PackageVerificationException($"{package} names {path}, which it does not have.");
            }

            if (!moved.Add(target[root.Length..]))
            {
                throw new PackageVerificationException($"{package} lists '{path}' twice.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(source, target);
        }

        return moved;
    }

    private static void Copy(SafeFileHandle file, long offset, long size, string target, CancellationToken ct)
    {
        using var input = new SelfExtractingArchive.WindowStream(file, offset, size, ct);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output, 1 << 20);
    }
}
