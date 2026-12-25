using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Dydus.Windows.Trust;

/// <summary>
/// The parts of a Windows program's headers that say where its data is: sections, data directories and resources. The program
/// may lie inside another file. Every offset is checked against the program's own range before it is used. Offsets returned
/// here count from the start of the file.
/// </summary>
internal sealed class PeHeaders
{
    public const int ResourceDirectory = 2;
    public const int SecurityDirectory = 4;

    /// <summary>WHY a limit: real installers have a handful, the header could claim 65535.</summary>
    private const int MaxResourceEntries = 4096;

    private readonly SafeFileHandle _file;
    private readonly long _end;
    private readonly List<(uint Address, uint Size)> _directories;

    private PeHeaders(SafeFileHandle file, long end, List<(uint Address, uint Size)> directories, List<PeSection> sections)
    {
        _file = file;
        _end = end;
        _directories = directories;
        Sections = sections;
    }

    public IReadOnlyList<PeSection> Sections { get; }

    /// <summary>The offset right after the last section with data; what follows was appended to the program.</summary>
    public long SectionsEnd => Sections.Where(s => s.Size > 0).Select(s => s.Offset + s.Size).DefaultIfEmpty(0).Max();

    /// <summary>A data directory as the header has it; null when the header has fewer.</summary>
    public (uint Address, uint Size)? Directory(int index) => index < _directories.Count ? _directories[index] : null;

    /// <param name="start">Where the program starts in the file.</param>
    /// <param name="end">Where it ends.</param>
    /// <exception cref="PackageVerificationException">Not a Windows program, or its headers are cut off.</exception>
    public static PeHeaders Read(SafeFileHandle file, long start, long end)
    {
        Span<byte> dos = stackalloc byte[64];
        SelfExtractingArchive.ReadExactly(file, dos, start, end);
        if (dos[0] != 'M' || dos[1] != 'Z')
        {
            throw new PackageVerificationException("The installer is not a Windows executable.");
        }

        long pe = start + BinaryPrimitives.ReadUInt32LittleEndian(dos[0x3C..]);
        Span<byte> coff = stackalloc byte[24];
        SelfExtractingArchive.ReadExactly(file, coff, pe, end);
        if (!coff[..4].SequenceEqual("PE\0\0"u8))
        {
            throw new PackageVerificationException("The installer is not a Windows executable.");
        }

        int sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(coff[6..]);
        byte[] optional = new byte[BinaryPrimitives.ReadUInt16LittleEndian(coff[20..])];
        SelfExtractingArchive.ReadExactly(file, optional, pe + 24, end);

        // PE32 has the data directories at 96, PE32+ at 112; both have NumberOfRvaAndSizes right before them.
        int first = optional.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(optional) switch
        {
            0x10b => 96,
            0x20b => 112,
            _ => -1,
        } : -1;
        var directories = new List<(uint Address, uint Size)>();
        if (first > 0 && optional.Length >= first)
        {
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(first - 4));
            for (int at = first; directories.Count < count && at + 8 <= optional.Length; at += 8)
            {
                directories.Add((BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(at)), BinaryPrimitives.ReadUInt32LittleEndian(optional.AsSpan(at + 4))));
            }
        }

        byte[] table = new byte[sectionCount * 40];
        SelfExtractingArchive.ReadExactly(file, table, pe + 24 + optional.Length, end);
        var sections = new List<PeSection>(sectionCount);
        for (int i = 0; i < sectionCount; i++)
        {
            var row = table.AsSpan(i * 40, 40);
            sections.Add(new PeSection(
                Encoding.ASCII.GetString(row[..8]).TrimEnd('\0'),
                BinaryPrimitives.ReadUInt32LittleEndian(row[12..]),
                start + BinaryPrimitives.ReadUInt32LittleEndian(row[20..]),
                BinaryPrimitives.ReadUInt32LittleEndian(row[16..])));
        }

        return new PeHeaders(file, end, directories, sections);
    }

    /// <summary>
    /// The one resource with this type name and number, whatever its language; null when there is none, or more than one.
    /// </summary>
    /// <exception cref="PackageVerificationException">The resource table is cut off or points outside its section.</exception>
    public (long Offset, long Size)? FindResource(string type, int number)
    {
        if (Directory(ResourceDirectory) is not { Size: > 0 } directory)
        {
            return null;
        }

        var (table, section) = Locate(directory.Address);
        long end = section.Offset + section.Size;
        if (Entries(table, 0, end).FirstOrDefault(e => e.Name == type) is not { IsFolder: true } types
            || Entries(table, types.Target, end).FirstOrDefault(e => e.Name is null && e.Number == number) is not { IsFolder: true } numbers
            || Entries(table, numbers.Target, end) is not [{ IsFolder: false } data])
        {
            return null;
        }

        Span<byte> entry = stackalloc byte[8];
        SelfExtractingArchive.ReadExactly(_file, entry, table + data.Target, end);
        var (offset, owner) = Locate(BinaryPrimitives.ReadUInt32LittleEndian(entry));
        long size = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
        return offset + size <= owner.Offset + owner.Size
            ? (offset, size)
            : throw new PackageVerificationException("The installer's resource table points outside the program.");
    }

    /// <summary>Where an address of the loaded program is in the file.</summary>
    private (long Offset, PeSection Section) Locate(uint address)
    {
        foreach (var section in Sections)
        {
            if (address >= section.Address && address - section.Address < section.Size && section.Offset + section.Size <= _end)
            {
                return (section.Offset + (address - section.Address), section);
            }
        }

        throw new PackageVerificationException("The installer's resource table points outside the program.");
    }

    /// <summary>The entries of one level of the resource table (Microsoft Learn, "PE Format", "The .rsrc Section").</summary>
    private List<ResourceEntry> Entries(long table, uint at, long end)
    {
        Span<byte> header = stackalloc byte[16];
        SelfExtractingArchive.ReadExactly(_file, header, table + at, end);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(header[12..]) + BinaryPrimitives.ReadUInt16LittleEndian(header[14..]);
        if (count > MaxResourceEntries)
        {
            throw new PackageVerificationException($"The installer's resource table has {count} entries.");
        }

        byte[] rows = new byte[count * 8];
        SelfExtractingArchive.ReadExactly(_file, rows, table + at + 16, end);
        var entries = new List<ResourceEntry>(count);
        for (int i = 0; i < count; i++)
        {
            uint name = BinaryPrimitives.ReadUInt32LittleEndian(rows.AsSpan(i * 8));
            uint target = BinaryPrimitives.ReadUInt32LittleEndian(rows.AsSpan((i * 8) + 4));

            // The highest bit says that the rest is a place in the table: of a name, or of the next level.
            entries.Add(new ResourceEntry(
                (name & HighBit) != 0 ? Name(table + (name & ~HighBit), end) : null,
                name & ~HighBit,
                (target & HighBit) != 0,
                target & ~HighBit));
        }

        return entries;
    }

    private const uint HighBit = 0x80000000;

    private string Name(long at, long end)
    {
        Span<byte> length = stackalloc byte[2];
        SelfExtractingArchive.ReadExactly(_file, length, at, end);
        byte[] text = new byte[BinaryPrimitives.ReadUInt16LittleEndian(length) * 2];
        SelfExtractingArchive.ReadExactly(_file, text, at + 2, end);
        return Encoding.Unicode.GetString(text);
    }

    private sealed record ResourceEntry(string? Name, uint Number, bool IsFolder, uint Target);
}

/// <param name="Address">Where it is in the loaded program.</param>
/// <param name="Offset">Where its data is in the file.</param>
internal sealed record PeSection(string Name, uint Address, long Offset, long Size);
