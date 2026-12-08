using System.Buffers.Binary;
using SharpCompress.Compressors.LZMA;

namespace Dydus.Windows.Trust;

/// <summary>
/// Reads one file out of a signed Nullsoft (NSIS) installer whose data is one solid LZMA stream (AMD's chipset
/// package). Used instead of running the installer, which would show its own setup and install its own extras. Run it
/// only on a file that already passed WinVerifyTrust and the expected signer check and is held open so nobody can
/// change it: the installer's data sits before the certificate table, so Authenticode covers it. The caller checks
/// the file it gets out (signature, version) again before using it.
/// <para>
/// Format, from NSIS's own <c>fileform.h</c> and checked on AMD's package 8.11.26.148: right after the last PE
/// section a 28-byte first header (flags, <c>0xDEADBEEF</c>, <c>NullsoftInst</c>, header length, length of all the
/// data from the first header on, CRC included), then 5 LZMA property bytes and one LZMA stream. Unpacked, that
/// stream is a row of blocks, each a 4-byte little-endian length and that many bytes: first the installer's script
/// header, then every file. Files have no names here (only the script knows them), so the caller picks the block by
/// its content.
/// </para>
/// </summary>
public static class NsisArchive
{
    /// <summary>One block. WHY 64 MiB: the biggest in AMD's package was 25 MB, the file we want 23 MB.</summary>
    public const int MaxFileBytes = 64 << 20;

    /// <summary>The whole unpacked stream. WHY 1 GiB: AMD's package unpacks to 145 MB.</summary>
    public const long MaxArchiveBytes = 1L << 30;

    public const int MaxFiles = 100_000;

    private const int FirstHeaderSize = 28;
    private const int PropertiesSize = 5;
    private const int CrcSize = 4;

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
            // WHY wrap everything: the decoder reports broken data with many exception types. Any of them means the
            // package can't be used, which callers handle as one case. Nothing is written in this part.
            throw new PackageVerificationException($"Could not read {name}: {ex.Message}", ex);
        }

        if (found is null)
        {
            return false;
        }

        using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(found);
        return true;
    }

    private static byte[]? Find(FileStream installer, Func<ReadOnlySpan<byte>, bool> matches, CancellationToken ct)
    {
        var file = installer.SafeFileHandle;
        var (start, certificates, fileLength) = SelfExtractingArchive.Overlay(file);
        Span<byte> header = stackalloc byte[FirstHeaderSize + PropertiesSize];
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

        long total = BinaryPrimitives.ReadInt32LittleEndian(header[24..]);
        long crc = (flags & NoCrcFlag) != 0 ? 0 : CrcSize;
        if (total < FirstHeaderSize + PropertiesSize + crc || start + total > certificates)
        {
            throw new PackageVerificationException("The installer's NSIS data runs past its signature.");
        }

        // WHY the CRC is not checked: Authenticode covers the same bytes and was checked before.
        byte[] properties = header[FirstHeaderSize..].ToArray();
        long compressed = total - FirstHeaderSize - PropertiesSize - crc;
        using var window = new BufferedStream(new SelfExtractingArchive.WindowStream(file, start + FirstHeaderSize + PropertiesSize, compressed, ct), 1 << 20);
        using var lzma = LzmaStream.Create(properties, window, compressed, -1, leaveOpen: true);

        byte[] buffer = [];
        byte[]? found = null;
        long unpacked = 0;
        Span<byte> length = stackalloc byte[4];
        for (int files = 0; ; files++)
        {
            ct.ThrowIfCancellationRequested();
            int got = lzma.ReadAtLeast(length, length.Length, throwOnEndOfStream: false);
            if (got == 0)
            {
                return found;
            }

            int size = BinaryPrimitives.ReadInt32LittleEndian(length);
            unpacked += got + (long)Math.Max(size, 0);
            if (got < length.Length || size < 0)
            {
                throw new PackageVerificationException("The installer's NSIS data is broken.");
            }

            if (files >= MaxFiles || unpacked > MaxArchiveBytes)
            {
                throw new PackageVerificationException($"The installer's NSIS data holds more than {MaxFiles} files or {MaxArchiveBytes} bytes.");
            }

            if (size > MaxFileBytes)
            {
                // WHY skipped, not refused: a block we don't want may be big; ours is far below the limit.
                Skip(lzma, size, ct);
                continue;
            }

            if (buffer.Length < size)
            {
                buffer = new byte[Math.Max(size, Math.Min(buffer.Length * 2, MaxFileBytes))];
            }

            lzma.ReadExactly(buffer, 0, size);
            if (files > 0 && matches(buffer.AsSpan(0, size)))
            {
                found = found is null ? buffer[..size] : throw new PackageVerificationException("More than one file in the installer looks like the one wanted.");
            }
        }
    }

    private static void Skip(Stream stream, int size, CancellationToken ct)
    {
        byte[] scratch = new byte[1 << 20];
        while (size > 0)
        {
            ct.ThrowIfCancellationRequested();
            int read = stream.Read(scratch, 0, Math.Min(size, scratch.Length));
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            size -= read;
        }
    }
}
