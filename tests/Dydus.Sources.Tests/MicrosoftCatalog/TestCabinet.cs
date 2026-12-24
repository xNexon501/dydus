using System.Buffers.Binary;
using System.Text;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

/// <summary>Makes a small cabinet without compression (Microsoft Learn, "Microsoft Cabinet Format"), one block for all files.</summary>
internal static class TestCabinet
{
    private const int HeaderSize = 36, FolderSize = 8, BlockHeaderSize = 8;

    public static byte[] Make(params (string Name, string Text)[] files)
    {
        byte[][] contents = [.. files.Select(f => Encoding.ASCII.GetBytes(f.Text))];
        byte[] data = [.. contents.SelectMany(c => c)];
        Assert.InRange(data.Length, 1, 32768);
        var entries = new MemoryStream();
        int offset = 0;
        foreach (var (file, content) in files.Zip(contents))
        {
            byte[] entry = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(entry, content.Length);
            BinaryPrimitives.WriteInt32LittleEndian(entry.AsSpan(4), offset);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(10), 0x5D98);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(14), 0x20);
            entries.Write(entry);
            entries.Write([.. Encoding.ASCII.GetBytes(file.Name), 0]);
            offset += content.Length;
        }

        int blockAt = HeaderSize + FolderSize + (int)entries.Length;
        byte[] cabinet = new byte[blockAt + BlockHeaderSize + data.Length];
        var span = cabinet.AsSpan();
        "MSCF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], cabinet.Length);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], HeaderSize + FolderSize);
        span[24] = 3;
        span[25] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(span[26..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(span[28..], (ushort)files.Length);
        BinaryPrimitives.WriteInt32LittleEndian(span[HeaderSize..], blockAt);
        BinaryPrimitives.WriteUInt16LittleEndian(span[(HeaderSize + 4)..], 1);
        entries.ToArray().CopyTo(span[(HeaderSize + FolderSize)..]);
        BinaryPrimitives.WriteUInt16LittleEndian(span[(blockAt + 4)..], (ushort)data.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span[(blockAt + 6)..], (ushort)data.Length);
        data.CopyTo(span[(blockAt + BlockHeaderSize)..]);
        return cabinet;
    }
}
