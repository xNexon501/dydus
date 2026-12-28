using System.Buffers.Binary;
using System.Text;
using SharpCompress.Compressors.Xz;

namespace Dydus.Windows.Tests.Trust;

/// <summary>
/// Writes small 7z archives in the layout 7-Zip's threads leave behind: solid blocks made of runs that don't refer to each other. WHY our
/// own writer: the library's one puts every file into a block of its own, and 7-Zip starts a new run only after 256 KB or more. The data
/// is stored in LZMA2's plain chunks.
/// </summary>
internal static class SevenZipTestArchive
{
    public const ulong Lzma2 = 0x21;
    public const ulong Aes = 0x06F10701;

    private const int HeaderStart = 32;
    private const ulong X86Filter = 0x03030103;

    /// <param name="Crc">Another checksum than the right one.</param>
    /// <param name="Size">Another size than the right one.</param>
    public sealed record Entry(string Name, byte[] Data, uint? Crc = null, long? Size = null, uint Attributes = 0x20);

    /// <param name="Runs">Where in the block a new run starts, besides its beginning.</param>
    public sealed record Block(bool X86, int[] Runs, params Entry[] Files)
    {
        public ulong Method { get; init; } = Lzma2;

        /// <summary>Changes the packed data.</summary>
        public Func<byte[], byte[]> Damage { get; init; } = packed => packed;
    }

    public static byte[] Build(params Block[] blocks)
    {
        using var archive = new MemoryStream();
        archive.Write([(byte)'7', (byte)'z', 0xBC, 0xAF, 0x27, 0x1C, 0, 4]);
        archive.SetLength(HeaderStart);
        archive.Position = HeaderStart;
        var sizes = new List<long>();
        foreach (var block in blocks)
        {
            byte[] packed = block.Damage(Pack(block));
            archive.Write(packed);
            sizes.Add(packed.Length);
        }

        long end = archive.Position;
        archive.Write(Header(blocks, sizes));
        byte[] bytes = archive.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(12), end - HeaderStart);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(20), bytes.Length - end);
        Seal(bytes);
        return bytes;
    }

    /// <summary>Where the header with the names and sizes starts.</summary>
    public static int HeaderOf(byte[] archive) => HeaderStart + (int)BinaryPrimitives.ReadInt64LittleEndian(archive.AsSpan(12));

    /// <summary>Makes the checksums of the headers right again.</summary>
    public static void Seal(byte[] archive)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(28), Checksum(archive.AsSpan(HeaderOf(archive))));
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(8), Checksum(archive.AsSpan(12, 20)));
    }

    public static uint Checksum(ReadOnlySpan<byte> data) => ~Crc32.Update(Crc32.DefaultSeed, data);

    /// <summary>
    /// 7-Zip's filter for x86 programs the way it is applied before packing. WHY from the newer Bra86.c (one try, the state as a mask of
    /// the last three bytes): the code under test follows the older one, so a mistake in one of them shows.
    /// </summary>
    public static byte[] Filter(byte[] plain)
    {
        byte[] data = [.. plain];
        uint mask = 0;
        int at = 0;
        while (true)
        {
            int next = at;
            while (next < data.Length - 4 && (data[next] & 0xFE) != 0xE8)
            {
                next++;
            }

            if (next >= data.Length - 4)
            {
                return data;
            }

            mask = next - at > 2 ? 0 : mask >> (next - at);
            at = next;
            if (mask != 0 && (mask > 4 || mask == 3 || IsSign(data[at + (int)(mask >> 1) + 1])))
            {
                mask = (mask >> 1) | 4;
                at++;
                continue;
            }

            if (!IsSign(data[at + 4]))
            {
                mask = (mask >> 1) | 4;
                at++;
                continue;
            }

            uint target = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at + 1));
            uint current = (uint)at + 5;
            target += current;
            if (mask != 0)
            {
                int shift = (int)(mask & 6) << 2;
                if (IsSign((byte)(target >> shift)))
                {
                    target ^= (0x100u << shift) - 1;
                    target += current;
                }

                mask = 0;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at + 1), (target & 0x00FFFFFF) | ((target >> 24 & 1) == 0 ? 0 : 0xFF000000));
            at += 5;
        }
    }

    private static bool IsSign(byte value) => value is 0 or 0xFF;

    private static byte[] Pack(Block block)
    {
        byte[] data = [.. block.Files.SelectMany(f => f.Data)];
        if (block.X86)
        {
            data = Filter(data);
        }

        using var packed = new MemoryStream();
        int[] ends = [.. block.Runs, data.Length];
        int at = 0;
        foreach (int end in ends)
        {
            for (bool fresh = true; at < end; fresh = false)
            {
                int length = Math.Min(end - at, 1 << 16);
                packed.Write([fresh ? (byte)1 : (byte)2, (byte)((length - 1) >> 8), (byte)(length - 1)]);
                packed.Write(data, at, length);
                at += length;
            }
        }

        packed.WriteByte(0);
        return packed.ToArray();
    }

    private static byte[] Header(Block[] blocks, List<long> packed)
    {
        // The numbers are those of 7-Zip's 7zFormat.txt. An empty file is listed, but belongs to no block.
        var header = new List<byte> { 0x01, 0x04, 0x06 };
        var stored = blocks.Select(b => b.Files.Where(f => SizeOf(f) > 0).ToList()).ToList();
        Number(header, 0);
        Number(header, blocks.Length);
        header.Add(0x09);
        packed.ForEach(size => Number(header, size));
        header.AddRange([0x00, 0x07, 0x0B]);
        Number(header, blocks.Length);
        header.Add(0x00);
        foreach (var block in blocks)
        {
            Number(header, block.X86 ? 2 : 1);
            if (block.X86)
            {
                Coder(header, X86Filter, []);
            }

            // 4 MB of dictionary.
            Coder(header, block.Method, [20]);
            if (block.X86)
            {
                header.AddRange([0, 1]);
            }
        }

        header.Add(0x0C);
        for (int i = 0; i < blocks.Length; i++)
        {
            for (int coder = blocks[i].X86 ? 0 : 1; coder < 2; coder++)
            {
                Number(header, stored[i].Sum(SizeOf));
            }
        }

        header.AddRange([0x00, 0x08, 0x0D]);
        stored.ForEach(files => Number(header, files.Count));
        header.Add(0x09);
        stored.ForEach(files => files.SkipLast(1).ToList().ForEach(f => Number(header, SizeOf(f))));
        header.AddRange([0x0A, 0x01]);
        stored.ForEach(files => files.ForEach(f => Add(header, f.Crc ?? Checksum(f.Data))));
        header.AddRange([0x00, 0x00, 0x05]);

        var all = blocks.SelectMany(b => b.Files).ToList();
        Number(header, all.Count);
        bool[] empty = [.. all.Select(f => SizeOf(f) == 0)];
        Property(header, 0x0E, Bits(empty));
        Property(header, 0x0F, Bits([.. empty.Where(e => e)]));
        Property(header, 0x11, [0, .. all.SelectMany(f => Encoding.Unicode.GetBytes(f.Name + "\0"))]);
        var attributes = new List<byte> { 1, 0 };
        all.ForEach(f => Add(attributes, f.Attributes));
        Property(header, 0x15, [.. attributes]);
        header.AddRange([0x00, 0x00]);
        return [.. header];
    }

    private static long SizeOf(Entry file) => file.Size ?? file.Data.Length;

    private static void Coder(List<byte> header, ulong method, byte[] properties)
    {
        byte[] id = [.. BitConverter.GetBytes(method).Reverse().SkipWhile(b => b == 0)];
        header.Add((byte)(id.Length | (properties.Length > 0 ? 0x20 : 0)));
        header.AddRange(id);
        if (properties.Length > 0)
        {
            Number(header, properties.Length);
            header.AddRange(properties);
        }
    }

    private static void Property(List<byte> header, byte id, byte[] data)
    {
        if (data.Length > 0)
        {
            header.Add(id);
            Number(header, data.Length);
            header.AddRange(data);
        }
    }

    private static byte[] Bits(bool[] values)
    {
        byte[] bytes = new byte[(values.Length + 7) / 8];
        for (int i = 0; i < values.Length; i++)
        {
            bytes[i / 8] |= (byte)(values[i] ? 0x80 >> (i % 8) : 0);
        }

        return bytes;
    }

    private static void Add(List<byte> header, uint value) => header.AddRange(BitConverter.GetBytes(value));

    /// <summary>One byte, or 0xFF and eight: both are allowed for any number.</summary>
    private static void Number(List<byte> header, long value)
    {
        if (value < 0x80)
        {
            header.Add((byte)value);
            return;
        }

        header.Add(0xFF);
        header.AddRange(BitConverter.GetBytes(value));
    }
}
