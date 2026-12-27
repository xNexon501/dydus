using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Dydus.Core;

namespace Dydus.Sources;

/// <summary>
/// On-disk cache of source responses, so repeated checks don't hammer the source.
/// Only responses that parsed successfully are stored. Entries expire after <see cref="Ttl"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every entry is a gzip file of its own. WHY packed: Microsoft Defender scans a file when it is first read, and again after
/// every update of its signatures. For a web page of more than 4 KB that takes about 40 ms, for the same page packed 4 ms, and
/// a check reads more than a hundred of them (measured 2026-12-27: 6 s against 0.6 s for all entries). They also take less than
/// a third of the space.
/// </para>
/// The cache is in the user's profile, so the user (or anything running as the user) can write any entry, and the
/// elevated app reads it. WHY that is acceptable: an entry is parsed like a network answer (same parser, same size
/// limit), and nothing read from it decides what is installed: download links are never cached, and a downloaded
/// package is checked again from its own signed INF before an install.
/// </remarks>
public sealed class ResponseCache
{
    /// <summary>Larger entries, packed or unpacked, are treated as missing (the network answer has the same limit).</summary>
    public const long MaxEntryBytes = 4 * 1024 * 1024;

    public ResponseCache(string directory, TimeSpan ttl)
    {
        Directory = directory;
        Ttl = ttl;
    }

    private int _cleaned;

    public string Directory { get; }

    public TimeSpan Ttl { get; }

    /// <summary><c>%LOCALAPPDATA%\Dydus\cache\&lt;name&gt;</c>.</summary>
    /// <param name="ttl">24 hours when not given.</param>
    public static ResponseCache Default(string name, TimeSpan? ttl = null) => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dydus", "cache", name),
        ttl ?? TimeSpan.FromHours(24));

    public bool TryGet(string key, out string value)
    {
        byte[]? bytes = GetBytes(key);
        value = bytes is null ? "" : Encoding.UTF8.GetString(bytes);
        return bytes is not null;
    }

    /// <summary>An entry of <see cref="SetBytes"/>, byte for byte; null when there is none.</summary>
    public byte[]? GetBytes(string key)
    {
        string path = PathFor(key);
        try
        {
            // Through UserProfile: the cache is in the user's profile, see there.
            byte[]? packed = UserProfile.Run(() =>
            {
                var info = new FileInfo(path);
                if (!info.Exists || DateTime.UtcNow - info.LastWriteTimeUtc > Ttl)
                {
                    return null;
                }

                // WHY the length of the open file: another one can stand there since the look above. WHY CanSeek: a link to a pipe
                // has no length, and asking for it is an error.
                using var file = File.OpenRead(path);
                if (!file.CanSeek || file.Length > MaxEntryBytes)
                {
                    return null;
                }

                byte[] bytes = new byte[file.Length];
                file.ReadExactly(bytes);
                return bytes;
            });
            return packed is null ? null : Unpack(packed);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    public void Set(string key, string value) => SetBytes(key, Encoding.UTF8.GetBytes(value));

    /// <summary>Keeps a response as it was received. WHY not as text: a published hash is of the bytes.</summary>
    public void SetBytes(string key, byte[] value)
    {
        string path = PathFor(key);
        byte[] packed = Pack(value);
        try
        {
            UserProfile.Run(() =>
            {
                System.IO.Directory.CreateDirectory(Directory);

                // Write then rename, so a parallel reader or a crash never sees a half-written entry.
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp, packed);
                File.Move(temp, path, overwrite: true);
                RemoveExpiredOnce();
            });
        }
        catch (IOException)
        {
            // A cache that can't be written is only slower, never wrong.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static byte[] Pack(byte[] value)
    {
        var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal))
        {
            gzip.Write(value);
        }

        return packed.ToArray();
    }

    /// <summary>
    /// The value of a packed entry, or null when it is not a whole one. WHY by the length that gzip keeps in the last four bytes:
    /// <see cref="GZipStream"/> takes a file that was cut off for a shorter one, without an error. No more than this length is
    /// ever unpacked, so a small file that would grow to gigabytes ends here too.
    /// </summary>
    /// <exception cref="InvalidDataException">Not gzip, or damaged (the checksum of gzip).</exception>
    /// <exception cref="EndOfStreamException">Less in it than it says.</exception>
    private static byte[]? Unpack(byte[] packed)
    {
        uint length = packed.Length < sizeof(uint) ? 0 : BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(^sizeof(uint)..));
        if (length is 0 or > (uint)MaxEntryBytes)
        {
            return null;
        }

        byte[] value = new byte[length];
        using var gzip = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress);
        gzip.ReadExactly(value);

        // WHY one more read: it has to be the end, and the checksum is only compared there.
        return gzip.ReadByte() < 0 ? value : null;
    }

    /// <summary>
    /// Deletes this cache's entries nobody can use any more. WHY: an entry is only ever replaced by the same request, and a
    /// check leaves a few hundred of them, most for driver versions that are never asked about again.
    /// </summary>
    private void RemoveExpiredOnce()
    {
        if (Interlocked.Exchange(ref _cleaned, 1) != 0)
        {
            return;
        }

        foreach (var file in new DirectoryInfo(Directory).EnumerateFiles())
        {
            // ".html": the entries of version 0.9.5 and older, which were not packed.
            if (file.Extension is ".gz" or ".html" or ".tmp" && DateTime.UtcNow - file.LastWriteTimeUtc > Ttl)
            {
                try
                {
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use or protected: the next run tries again.
                }
            }
        }
    }

    /// <summary>WHY a hash: keys are URLs with characters that aren't valid in file names.</summary>
    private string PathFor(string key) =>
        Path.Combine(Directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".gz");
}
