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
}
