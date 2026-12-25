using System.Buffers.Binary;
using System.Text;

namespace Dydus.Windows.Tests.Trust;

/// <summary>Builds stand-ins for signed vendor installers: a minimal PE file with data appended after its only section.</summary>
internal static class TestPe
{
    public const int SectionStart = 0x200;
    public const int SectionSize = 0x200;
    public const int SectionEnd = SectionStart + SectionSize;

    /// <summary>
    /// Writes a minimal PE32+ file: DOS header, PE header with a security directory entry, one section, then
    /// <paramref name="gap"/> zero bytes, the archive, and a stand-in certificate table (its content isn't read).
    /// </summary>
    public static string Write(string directory, byte[] archive, int gap = 0, bool signed = true, int certificateOffsetFromArchiveEnd = 0)
    {
        const int pe = 0x40;
        const int optionalSize = 240;
        const int optional = pe + 24;
        byte[] headers = new byte[SectionStart];
        headers[0] = (byte)'M';
        headers[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(0x3C), pe);
        Encoding.ASCII.GetBytes("PE\0\0").CopyTo(headers, pe);
        BinaryPrimitives.WriteUInt16LittleEndian(headers.AsSpan(pe + 4), 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(headers.AsSpan(pe + 6), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(headers.AsSpan(pe + 20), optionalSize);
        BinaryPrimitives.WriteUInt16LittleEndian(headers.AsSpan(optional), 0x20b);
        BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(optional + 108), 16);

        int certificates = SectionEnd + gap + archive.Length + certificateOffsetFromArchiveEnd;
        const int certificatesSize = 16;
        if (signed)
        {
            BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(optional + 112 + 32), certificates);
            BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(optional + 112 + 36), certificatesSize);
        }

        int section = optional + optionalSize;
        Encoding.ASCII.GetBytes(".text").CopyTo(headers, section);
        BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(section + 16), SectionSize);
        BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(section + 20), SectionStart);

        using var file = new MemoryStream();
        file.Write(headers);
        file.Write(new byte[SectionSize + gap]);
        file.Write(archive);
        file.SetLength(Math.Max(file.Length, certificates + certificatesSize));

        string path = Path.Combine(directory, $"installer-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(path, file.ToArray());
        return path;
    }

    /// <summary>
    /// A PE32+ file with these sections. A section called <c>.rsrc</c> becomes the resource directory; <paramref name="appended"/> goes after the
    /// last section, then a stand-in certificate table unless <paramref name="signed"/> is false.
    /// </summary>
    public static byte[] Build(IReadOnlyList<(string Name, byte[] Data)> sections, byte[]? appended = null, bool signed = true)
    {
        const int pe = 0x40;
        const int optional = pe + 24;
        const int optionalSize = 240;
        const int certificatesSize = 16;
        byte[] headers = new byte[0x400];
        headers[0] = (byte)'M';
        headers[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(0x3C), pe);
        Encoding.ASCII.GetBytes("PE\0\0").CopyTo(headers, pe);
        BinaryPrimitives.WriteUInt16LittleEndian(headers.AsSpan(pe + 6), (ushort)sections.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(headers.AsSpan(pe + 20), optionalSize);
        BinaryPrimitives.WriteUInt16LittleEndian(headers.AsSpan(optional), 0x20b);
        BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(optional + 108), 16);

        using var file = new MemoryStream();
        file.Write(headers);
        for (int i = 0; i < sections.Count; i++)
        {
            var (name, data) = sections[i];
            int row = optional + optionalSize + (i * 40);
            Encoding.ASCII.GetBytes(name).CopyTo(headers, row);
            BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(row + 8), data.Length);
            BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(row + 12), AddressOf(i));
            BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(row + 16), data.Length);
            BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(row + 20), (int)file.Length);
            if (name == ".rsrc")
            {
                BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(optional + 112 + 16), AddressOf(i));
                BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(optional + 112 + 20), data.Length);
            }

            file.Write(data);
        }

        file.Write(appended ?? []);
        if (signed)
        {
            BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(optional + 112 + 32), (int)file.Length);
            BinaryPrimitives.WriteInt32LittleEndian(headers.AsSpan(optional + 112 + 36), certificatesSize);
            file.Write(new byte[certificatesSize]);
        }

        file.Position = 0;
        file.Write(headers);
        return file.ToArray();
    }

    /// <summary>Where <see cref="Build"/> says a section is in the loaded program.</summary>
    public static int AddressOf(int section) => 0x1000 + (section * 0x1000000);

    /// <summary>A resource section with one resource, for the section at <paramref name="address"/>.</summary>
    public static byte[] Resource(string type, int number, byte[] data, int address, int? claimedSize = null)
    {
        // Three levels with one entry each (type, number, language), then the data entry, the type's name and the data.
        byte[] name = Encoding.Unicode.GetBytes(type);
        const int entryAt = 72;
        const int nameAt = 88;
        int dataAt = nameAt + 2 + name.Length;
        byte[] section = new byte[dataAt + data.Length];
        void Level(int at, bool named, uint id, uint target)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(at + (named ? 12 : 14)), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(at + 16), id);
            BinaryPrimitives.WriteUInt32LittleEndian(section.AsSpan(at + 20), target);
        }

        Level(0, named: true, 0x80000000 | nameAt, 0x80000000 | 24);
        Level(24, named: false, (uint)number, 0x80000000 | 48);
        Level(48, named: false, 1033, entryAt);
        BinaryPrimitives.WriteInt32LittleEndian(section.AsSpan(entryAt), address + dataAt);
        BinaryPrimitives.WriteInt32LittleEndian(section.AsSpan(entryAt + 4), claimedSize ?? data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(section.AsSpan(nameAt), (ushort)type.Length);
        name.CopyTo(section, nameAt + 2);
        data.CopyTo(section, dataAt);
        return section;
    }
}
