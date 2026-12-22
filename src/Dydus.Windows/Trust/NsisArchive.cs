using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;
using SharpCompress.Compressors.LZMA;

namespace Dydus.Windows.Trust;

/// <summary>
/// Reads files out of a signed Nullsoft (NSIS) installer packed with LZMA (AMD's chipset package, the installer of AMD
/// Software). Used instead of running the installer, which would show its own setup and install its own extras. Run it
/// only on a file that already passed WinVerifyTrust and the expected signer check and is held open so nobody can
/// change it: the installer's data sits before the certificate table, so Authenticode covers it. The caller checks
/// the file it gets out (signature, version) again before using it.
/// <para>
/// Format, from NSIS's own <c>fileform.h</c> and checked on AMD's packages: right after the last PE section a 28-byte
/// first header (flags, <c>0xDEADBEEF</c>, <c>NullsoftInst</c>, header length, length of all the data from the first
/// header on, CRC included), then a row of blocks, each a 4-byte little-endian length and its bytes: first the
/// installer's script header, then every file. "Solid" (chipset 8.11.26.148): 5 LZMA property bytes and one LZMA stream
/// that the whole row comes out of. Not solid (AMD Software 26.12.1 and 26.12.2): each block is packed on its own, with
/// property bytes of its own, when the highest bit of its length is set, and stored as it is when not. Files have no names here (only the script knows them), so the caller picks the block by
/// its content.
/// </para>
/// </summary>
public static class NsisArchive
{
    /// <summary>One block that is held in memory. WHY 64 MiB: the biggest in AMD's package was 25 MB, the file we want 23 MB.</summary>
    public const int MaxFileBytes = 64 << 20;

    /// <summary>The whole unpacked stream. WHY 1 GiB: AMD's package unpacks to 145 MB.</summary>
    public const long MaxArchiveBytes = 1L << 30;

    public const int MaxFiles = 100_000;

    private const int FirstHeaderSize = 28;
    private const int PropertiesSize = 5;
    private const int CrcSize = 4;
    private const int LengthSize = 4;

    /// <summary>In a block's length: the block is packed on its own.</summary>
    private const uint PackedFlag = 0x8000_0000;

    /// <summary>The first LZMA property byte with the settings NSIS always uses.</summary>
    private const byte LzmaMark = 0x5D;

    /// <summary>Bits NSIS defines for the first header's flags (uninstaller, silent, no CRC, force CRC).</summary>
    private const uint KnownFlags = 0xF;

    private const uint NoCrcFlag = 4;

    private static ReadOnlySpan<byte> Magic => [0xEF, 0xBE, 0xAD, 0xDE, (byte)'N', (byte)'u', (byte)'l', (byte)'l', (byte)'s', (byte)'o', (byte)'f', (byte)'t', (byte)'I', (byte)'n', (byte)'s', (byte)'t'];

    /// <summary>
    /// Writes the one block for which <paramref name="matches"/> is true to <paramref name="targetPath"/> (a new file).
    /// False when no block matches; nothing is written then. Every block is read, so two matching blocks are refused
    /// instead of taking whichever comes first.
    /// </summary>
    /// <exception cref="PackageVerificationException">Not an NSIS installer we can read, a limit exceeded, broken data, or more than one block matches.</exception>
    /// <exception cref="IOException">Writing the output failed (e.g. the disk is full, or the file exists).</exception>
    /// <exception cref="UnauthorizedAccessException">Writing the output was denied.</exception>
    public static bool ExtractOne(FileStream installer, Func<ReadOnlySpan<byte>, bool> matches, string targetPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(installer);
        ArgumentNullException.ThrowIfNull(matches);
        string name = Path.GetFileName(installer.Name);
        byte[]? found;
        try
        {
            found = Find(installer, matches, ct);
        }
        catch (Exception ex) when (ex is not (PackageVerificationException or OperationCanceledException))
        {
            throw Unreadable(installer, ex);
        }

        if (found is null)
        {
            return false;
        }

        using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(found);
        return true;
    }

    /// <summary>
    /// Writes every block that begins with <paramref name="beginning"/> into <paramref name="folder"/>, as <c>0</c>,
    /// <c>1</c> and so on with <paramref name="extension"/>. Returns their paths. WHY straight to the disk: AMD Software is
    /// one block of 182 MB.
    /// </summary>
    /// <exception cref="PackageVerificationException">Not an NSIS installer we can read, a limit exceeded, or broken data.</exception>
    /// <exception cref="IOException">Writing the output failed (e.g. the disk is full, or a file exists).</exception>
    /// <exception cref="UnauthorizedAccessException">Writing the output was denied.</exception>
    public static IReadOnlyList<string> ExtractStartingWith(FileStream installer, ReadOnlyMemory<byte> beginning, string folder, string extension, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(installer);
        ArgumentOutOfRangeException.ThrowIfZero(beginning.Length);
        var written = new List<string>();
        bool outputFailed = false;
        byte[] first = new byte[beginning.Length];
        byte[] buffer = new byte[1 << 20];
        try
        {
            ReadBlocks(installer, (index, block) =>
            {
                int start = block.ReadAtLeast(first, first.Length, throwOnEndOfStream: false);
                if (index == 0 || !first.AsSpan(0, start).SequenceEqual(beginning.Span))
                {
                    return;
                }

                string path = Path.Combine(folder, $"{written.Count}{extension}");
                using var output = Open(() => new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
                Put(() => output.Write(first));
                for (int read; (read = block.Read(buffer, 0, buffer.Length)) > 0;)
                {
                    Put(() => output.Write(buffer, 0, read));
                }

                Put(output.Flush);
                written.Add(path);
            }, ct);
        }
        catch (Exception ex) when (!outputFailed && ex is not (PackageVerificationException or OperationCanceledException))
        {
            throw Unreadable(installer, ex);
        }

        return written;

        FileStream Open(Func<FileStream> open)
        {
            FileStream? file = null;
            Put(() => file = open());
            return file!;
        }

        // WHY told apart: a full disk is no fault of the package.
        void Put(Action action)
        {
            try
            {
                action();
            }
            catch
            {
                outputFailed = true;
                throw;
            }
        }
    }

    /// <summary>
    /// WHY everything becomes one kind: the decoder reports broken data with many exception types. Any of them means the
    /// package can't be used, which callers handle as one case.
    /// </summary>
    private static PackageVerificationException Unreadable(FileStream installer, Exception ex) => new($"Could not read {Path.GetFileName(installer.Name)}: {ex.Message}", ex);

    private static byte[]? Find(FileStream installer, Func<ReadOnlySpan<byte>, bool> matches, CancellationToken ct)
    {
        byte[] buffer = new byte[1 << 20];
        byte[]? found = null;
        ReadBlocks(installer, (index, block) =>
        {
            int size = 0;
            for (int read; (read = block.Read(buffer, size, buffer.Length - size)) > 0;)
            {
                size += read;
                if (size > MaxFileBytes)
                {
                    // WHY skipped, not refused: a block we don't want may be big; ours is far below the limit.
                    return;
                }

                if (size == buffer.Length)
                {
                    Array.Resize(ref buffer, Math.Min(buffer.Length * 2, MaxFileBytes + 1));
                }
            }

            if (index > 0 && matches(buffer.AsSpan(0, size)))
            {
                found = found is null ? buffer[..size] : throw new PackageVerificationException("More than one file in the installer looks like the one wanted.");
            }
        }, ct);
        return found;
    }

    /// <summary>
    /// Goes through all blocks. <paramref name="block"/> gets the number and a stream that ends where the block does; it need not
    /// read all of it. Number 0 is the script header.
    /// </summary>
    private static void ReadBlocks(FileStream installer, Action<int, Stream> block, CancellationToken ct)
    {
        var file = installer.SafeFileHandle;
        var (start, certificates, fileLength) = SelfExtractingArchive.Overlay(file);
        Span<byte> header = stackalloc byte[FirstHeaderSize + LengthSize + PropertiesSize];
        if (start + header.Length > certificates)
        {
            throw new PackageVerificationException("The installer carries no NSIS data.");
        }

        SelfExtractingArchive.ReadExactly(file, header, start, fileLength);
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (!header[4..20].SequenceEqual(Magic) || (flags & ~KnownFlags) != 0)
        {
            throw new PackageVerificationException("The installer is not an NSIS installer DYDUŚ can read.");
        }

        // WHY the CRC is not checked: Authenticode covers the same bytes and was checked before.
        long total = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
        long crc = (flags & NoCrcFlag) != 0 ? 0 : CrcSize;
        if (total < header.Length + crc || start + total > certificates)
        {
            throw new PackageVerificationException("The installer's NSIS data runs past its signature.");
        }

        var budget = new Budget(ct);
        long data = start + FirstHeaderSize, end = start + total - crc;

        // The script header is always packed. In a solid installer the property bytes come first, and their fifth byte, the top
        // of the dictionary size, is 0 there.
        bool each = (BinaryPrimitives.ReadUInt32LittleEndian(header[FirstHeaderSize..]) & PackedFlag) != 0
            && header[FirstHeaderSize + LengthSize] == LzmaMark;
        if (each)
        {
            ReadEach(file, data, end, block, budget);
        }
        else
        {
            ReadSolid(file, data, end, block, budget);
        }
    }

    private static void ReadSolid(SafeFileHandle file, long data, long end, Action<int, Stream> block, Budget budget)
    {
        using var lzma = Unpack(file, data, end - data, budget.Cancel, out var window);
        using var _ = window;
        Span<byte> length = stackalloc byte[LengthSize];
        for (int files = 0; ; files++)
        {
            budget.File(files);
            int got = lzma.ReadAtLeast(length, length.Length, throwOnEndOfStream: false);
            if (got == 0)
            {
                return;
            }

            int size = BinaryPrimitives.ReadInt32LittleEndian(length);
            if (got < length.Length || size < 0)
            {
                throw Broken();
            }

            using var stream = new BlockStream(lzma, size, budget);
            block(files, stream);

            // The next block comes out of the same stream, behind the rest of this one.
            stream.CopyTo(Stream.Null);
        }
    }

    private static void ReadEach(SafeFileHandle file, long data, long end, Action<int, Stream> block, Budget budget)
    {
        Span<byte> length = stackalloc byte[LengthSize];
        for (int files = 0; data < end; files++)
        {
            budget.File(files);
            if (end - data < length.Length)
            {
                throw Broken();
            }

            SelfExtractingArchive.ReadExactly(file, length, data, end);
            uint field = BinaryPrimitives.ReadUInt32LittleEndian(length);
            long size = field & ~PackedFlag;
            data += length.Length;
            if (size > end - data)
            {
                throw Broken();
            }

            if ((field & PackedFlag) == 0)
            {
                using var stored = new BlockStream(new SelfExtractingArchive.WindowStream(file, data, size, budget.Cancel), size, budget);
                block(files, stored);
            }
            else
            {
                using var lzma = Unpack(file, data, size, budget.Cancel, out var window);
                using var _ = window;
                using var stream = new BlockStream(lzma, size: null, budget);
                block(files, stream);
            }

            data += size;
        }
    }

    /// <summary>The LZMA stream in a part of the file that begins with its property bytes.</summary>
    private static LzmaStream Unpack(SafeFileHandle file, long start, long length, CancellationToken ct, out Stream window)
    {
        if (length < PropertiesSize)
        {
            throw Broken();
        }

        byte[] properties = new byte[PropertiesSize];
        SelfExtractingArchive.ReadExactly(file, properties, start, start + length);
        window = new BufferedStream(new SelfExtractingArchive.WindowStream(file, start + PropertiesSize, length - PropertiesSize, ct), 1 << 20);
        return LzmaStream.Create(properties, window, length - PropertiesSize, -1, leaveOpen: true);
    }

    private static PackageVerificationException Broken() => new("The installer's NSIS data is broken.");

    /// <summary>What is left of the limits, for all blocks together.</summary>
    private sealed class Budget(CancellationToken cancel)
    {
        private long _unpacked;

        public CancellationToken Cancel { get; } = cancel;

        public void File(int number)
        {
            Cancel.ThrowIfCancellationRequested();
            if (number >= MaxFiles)
            {
                throw Exceeded();
            }
        }

        public void Unpacked(int bytes)
        {
            Cancel.ThrowIfCancellationRequested();
            _unpacked += bytes;
            if (_unpacked > MaxArchiveBytes)
            {
                throw Exceeded();
            }
        }

        private static PackageVerificationException Exceeded() => new($"The installer's NSIS data holds more than {MaxFiles} files or {MaxArchiveBytes} bytes.");
    }

    /// <summary>One block: ends where it does and counts what comes out.</summary>
    /// <param name="size">Null when only the packed data knows where it ends.</param>
    private sealed class BlockStream(Stream inner, long? size, Budget budget) : Stream
    {
        private long? _left = size;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int wanted = (int)Math.Min(count, _left ?? count);
            if (wanted == 0)
            {
                return 0;
            }

            int read = inner.Read(buffer, offset, wanted);
            if (read == 0 && _left > 0)
            {
                throw new EndOfStreamException();
            }

            _left -= read;
            budget.Unpacked(read);
            return read;
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
