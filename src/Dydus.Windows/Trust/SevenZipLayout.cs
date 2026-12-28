using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;
using SharpCompress.Compressors.LZMA;

namespace Dydus.Windows.Trust;

/// <summary>A solid block of a 7z archive: files packed one after the other as one stream (7-Zip calls it a folder).</summary>
/// <param name="PackOffset">Where its packed data starts in the file.</param>
/// <param name="Size">Its size unpacked.</param>
/// <param name="Dictionary">LZMA2's property byte: how far back the data may refer.</param>
/// <param name="X86">The targets of jumps and calls were made absolute before packing (7-Zip's BCJ filter for programs).</param>
/// <param name="Files">How many files with content it holds.</param>
internal sealed record SolidBlock(long PackOffset, long PackSize, long Size, byte Dictionary, bool X86, int Files);

/// <summary>
/// Reads where the solid blocks of a 7z archive are, for <see cref="SolidUnpacker"/>. WHY our own reader: the library keeps this to
/// itself. It only knows the one layout AMD, HP and ASUS use (LZMA2, with or without the filter for x86 programs); for any other one,
/// and for a header it can't follow, the answer is null and the library unpacks the archive on one thread. Names, sizes and
/// checksums still come from the library, and every unpacked file has to match its checksum, so a mistake here can't let a wrong file through.
/// </summary>
internal static class SevenZipLayout
{
    /// <summary>The headers seen have about 10 to 20 KB.</summary>
    private const int MaxHeaderBytes = 16 << 20;

    private const int MaxBlocks = 100_000;

    /// <summary>LZMA2's property for 1.5 GB, the largest dictionary the library takes.</summary>
    private const byte MaxDictionary = 37;

    private const ulong Lzma = 0x030101;
    private const ulong Lzma2 = 0x21;
    private const ulong X86 = 0x03030103;

    /// <summary>The same filter under the short number newer versions know too.</summary>
    private const ulong X86Short = 0x04;

    /// <param name="start">Where the archive starts in the file.</param>
    public static IReadOnlyList<SolidBlock>? Read(SafeFileHandle file, long start, long length, CancellationToken ct)
    {
        try
        {
            return Blocks(file, start, length, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // WHY no error: the library reads the archive then, and says what is wrong with it.
            return null;
        }
    }

    private static List<SolidBlock>? Blocks(SafeFileHandle file, long start, long length, CancellationToken ct)
    {
        const int signature = 32;
        byte[] head = Read(file, start, signature);
        long data = start + signature;
        long headerOffset = BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(12));
        long headerSize = BinaryPrimitives.ReadInt64LittleEndian(head.AsSpan(20));
        if (headerSize is <= 0 or > MaxHeaderBytes || headerOffset < 0 || headerOffset > length - signature - headerSize)
        {
            return null;
        }

        var reader = new Reader(Read(file, data + headerOffset, (int)headerSize));
        byte kind = reader.Byte();
        if (kind == Id.PackedHeader)
        {
            if (Streams(ref reader) is not [{ Coders: [{ Method: Lzma } coder] } packed] || packed.Size is <= 0 or > MaxHeaderBytes || !packed.IsWithin(headerOffset))
            {
                return null;
            }

            using var window = new BufferedStream(new SelfExtractingArchive.WindowStream(file, data + packed.PackOffset, packed.PackSize, ct), 1 << 16);
            using var lzma = LzmaStream.Create(coder.Properties, window, packed.PackSize, packed.Size, leaveOpen: true);
            byte[] header = new byte[(int)packed.Size];
            lzma.ReadExactly(header);
            reader = new Reader(header);
            kind = reader.Byte();
        }

        if (kind != Id.Header || reader.Byte() != Id.Streams)
        {
            return null;
        }

        var blocks = new List<SolidBlock>();
        foreach (var folder in Streams(ref reader))
        {
            bool x86 = folder.Coders.Count == 2;
            var coder = folder.Coders[folder.Unpacker];
            if (coder is not { Method: Lzma2, Properties: [<= MaxDictionary and var dictionary] }
                || (x86 && folder.Coders[1 - folder.Unpacker] is not { Method: X86 or X86Short, Properties: [] })
                || !folder.IsWithin(headerOffset))
            {
                return null;
            }

            blocks.Add(new SolidBlock(data + folder.PackOffset, folder.PackSize, folder.Size, dictionary, x86, folder.Files));
        }

        return blocks;
    }

    private static byte[] Read(SafeFileHandle file, long offset, int count)
    {
        byte[] bytes = new byte[count];
        SelfExtractingArchive.ReadExactly(file, bytes, offset);
        return bytes;
    }

    /// <summary>Reads a StreamsInfo up to how many files each block holds; what comes after that is not needed.</summary>
    private static List<Folder> Streams(ref Reader reader)
    {
        Require(reader.Byte() == Id.PackInfo);
        long offset = reader.Number();
        long[] packed = new long[reader.Count(MaxBlocks)];
        Require(reader.Byte() == Id.Size);
        for (int i = 0; i < packed.Length; i++)
        {
            packed[i] = reader.Number();
        }

        reader.SkipDigestsAndEnd(packed.Length);
        Require(reader.Byte() == Id.UnpackInfo && reader.Byte() == Id.Folder);
        int count = reader.Count(MaxBlocks);

        // WHY equal: each block we know reads one packed stream.
        Require(count == packed.Length && reader.Byte() == 0);
        var folders = new List<Folder>(count);
        for (int i = 0; i < count; i++)
        {
            folders.Add(ReadFolder(ref reader));
        }

        Require(reader.Byte() == Id.UnpackSizes);
        for (int i = 0; i < count; i++)
        {
            long size = reader.Number();
            for (int coder = 1; coder < folders[i].Coders.Count; coder++)
            {
                // WHY equal: the filter changes bytes, not their number.
                Require(reader.Number() == size);
            }

            folders[i] = folders[i] with { PackOffset = offset, PackSize = packed[i], Size = size };
            offset = checked(offset + packed[i]);
        }

        reader.SkipDigestsAndEnd(count);
        if (reader.Byte() == Id.SubStreams && reader.Byte() == Id.FileCounts)
        {
            for (int i = 0; i < count; i++)
            {
                folders[i] = folders[i] with { Files = reader.Count(SelfExtractingArchive.MaxFiles * 10) };
            }
        }

        return folders;
    }

    private static Folder ReadFolder(ref Reader reader)
    {
        int count = reader.Count(2);
        Require(count > 0);
        var coders = new List<Coder>(count);
        for (int i = 0; i < count; i++)
        {
            byte flags = reader.Byte();

            // More than one stream in or out (BCJ2), or something newer than we know; no method has a number of more than 8 bytes.
            int length = flags & 0x0F;
            Require((flags & 0xD0) == 0 && length <= sizeof(ulong));
            ulong method = 0;
            foreach (byte b in reader.Bytes(length))
            {
                method = (method << 8) | b;
            }

            coders.Add(new Coder(method, (flags & 0x20) != 0 ? reader.Bytes(reader.Count(1024)).ToArray() : []));
        }

        int unpacker = 0;
        if (count == 2)
        {
            // "The input of this coder is the output of that one": that one reads the packed data.
            long filter = reader.Number();
            unpacker = reader.Count(1);
            Require(filter == 1 - unpacker);
        }

        return new Folder(coders, unpacker);
    }

    private static void Require(bool expected)
    {
        if (!expected)
        {
            throw new InvalidDataException("Not a 7z layout known here.");
        }
    }

    /// <summary>The property numbers of 7-Zip's format description (7zFormat.txt).</summary>
    private static class Id
    {
        public const byte End = 0x00;
        public const byte Header = 0x01;
        public const byte Streams = 0x04;
        public const byte PackInfo = 0x06;
        public const byte UnpackInfo = 0x07;
        public const byte SubStreams = 0x08;
        public const byte Size = 0x09;
        public const byte Digests = 0x0A;
        public const byte Folder = 0x0B;
        public const byte UnpackSizes = 0x0C;
        public const byte FileCounts = 0x0D;
        public const byte PackedHeader = 0x17;
    }

    private sealed record Coder(ulong Method, byte[] Properties);

    /// <param name="Unpacker">Which coder reads the packed data; the other one is the filter.</param>
    private sealed record Folder(IReadOnlyList<Coder> Coders, int Unpacker)
    {
        /// <summary>Counted from the end of the signature header.</summary>
        public long PackOffset { get; init; }

        public long PackSize { get; init; }

        public long Size { get; init; }

        public int Files { get; init; } = 1;

        public bool IsWithin(long end) => PackOffset >= 0 && PackSize >= 0 && PackOffset <= end - PackSize;
    }

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _rest = data;

        public byte Byte() => Bytes(1)[0];

        public ReadOnlySpan<byte> Bytes(int count)
        {
            Require(count <= _rest.Length);
            var bytes = _rest[..count];
            _rest = _rest[count..];
            return bytes;
        }

        /// <summary>7-Zip's number: the leading ones of the first byte say how many bytes follow, lowest first; its other bits are the highest ones.</summary>
        public long Number()
        {
            byte first = Byte();
            ulong value = 0;
            for (int i = 0, mask = 0x80; i < 8; i++, mask >>= 1)
            {
                if ((first & mask) == 0)
                {
                    value |= (ulong)(first & (mask - 1)) << (8 * i);
                    break;
                }

                value |= (ulong)Byte() << (8 * i);
            }

            return checked((long)value);
        }

        public int Count(int max)
        {
            long count = Number();
            Require(count <= max);
            return (int)count;
        }

        public void SkipDigestsAndEnd(int count)
        {
            byte id = Byte();
            if (id == Id.Digests)
            {
                int known = count;
                if (Byte() == 0)
                {
                    known = 0;
                    foreach (byte bits in Bytes((count + 7) / 8))
                    {
                        known += System.Numerics.BitOperations.PopCount(bits);
                    }
                }

                Bytes(checked(known * sizeof(uint)));
                id = Byte();
            }

            Require(id == Id.End);
        }
    }
}
