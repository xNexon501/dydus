using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Dydus.Windows;

/// <summary>
/// Reads a file as the drive gives it, past Windows' file cache. WHY: right after a file was written an ordinary read only compares
/// memory with memory, and says nothing about the stick.
/// </summary>
public static class UncachedFile
{
    private const int BufferSize = 1024 * 1024;

    /// <summary>
    /// <c>FILE_FLAG_NO_BUFFERING</c> wants buffers and sizes in whole sectors (Microsoft Learn, "File buffering"). WHY 64 KB: more
    /// than the largest sector in use, and what is a multiple of it is one of every smaller sector.
    /// </summary>
    private const int Alignment = 64 * 1024;

    /// <summary>Opens the file for <see cref="Hash"/>.</summary>
    public static SafeFileHandle Open(string path)
    {
        // .NET lets this value through to CreateFile, but has no name for it.
        const FileOptions NoBuffering = (FileOptions)0x20000000;
        try
        {
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, NoBuffering);
        }
        catch (IOException)
        {
            // Some network shares can't do it. An ordinary read still finds a file that did not arrive whole.
            return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
    }

    /// <summary>The SHA-256 (lowercase hex) and the size of the whole file; closes it.</summary>
    /// <param name="done">Gets the bytes read so far.</param>
    public static unsafe (string Sha256, long Bytes) Hash(SafeFileHandle file, CancellationToken ct, Action<long>? done = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        using var open = file;
        void* memory = NativeMemory.AlignedAlloc(BufferSize, Alignment);
        try
        {
            var buffer = new Span<byte>(memory, BufferSize);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            int read;
            do
            {
                ct.ThrowIfCancellationRequested();
                read = RandomAccess.Read(open, buffer, total);
                sha.AppendData(buffer[..read]);
                total += read;
                done?.Invoke(total);
            }
            while (read == BufferSize); // Less is the end of the file, and a read from there would not be aligned.

            return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
        }
        finally
        {
            NativeMemory.AlignedFree(memory);
        }
    }
}
