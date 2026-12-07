using System.Security.Cryptography;
using System.Text;
using Dydus.Core;

namespace Dydus.Sources;

/// <summary>
/// On-disk cache of source responses, so repeated checks don't hammer the source.
/// Only responses that parsed successfully are stored. Entries expire after <see cref="Ttl"/>.
/// </summary>
/// <remarks>
/// The cache is in the user's profile, so the user (or anything running as the user) can write any entry, and the
/// elevated app reads it. WHY that is acceptable: an entry is parsed like a network answer (same parser, same size
/// limit), and nothing read from it decides what is installed: download links are never cached, and a downloaded
/// package is checked again from its own signed INF before an install.
/// </remarks>
public sealed class ResponseCache
{
    /// <summary>Larger entries are treated as missing (the network answer has the same limit).</summary>
    public const long MaxEntryBytes = 4 * 1024 * 1024;

    public ResponseCache(string directory, TimeSpan ttl)
    {
        Directory = directory;
        Ttl = ttl;
    }

    public string Directory { get; }

    public TimeSpan Ttl { get; }

    /// <summary><c>%LOCALAPPDATA%\DYDUŚ\cache\&lt;name&gt;</c> with a 24 h TTL.</summary>
    public static ResponseCache Default(string name) => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dydus", "cache", name),
        TimeSpan.FromHours(24));

    public bool TryGet(string key, out string value)
    {
        string path = PathFor(key);
        try
        {
            // Through UserProfile: the cache is in the user's profile, see there.
            string? text = UserProfile.Run(() =>
            {
                var info = new FileInfo(path);
                return !info.Exists || info.Length > MaxEntryBytes || DateTime.UtcNow - info.LastWriteTimeUtc > Ttl
                    ? null
                    : File.ReadAllText(path, Encoding.UTF8);
            });
            value = text ?? "";
            return text is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            value = "";
            return false;
        }
    }

    public void Set(string key, string value)
    {
        string path = PathFor(key);
        try
        {
            UserProfile.Run(() =>
            {
                System.IO.Directory.CreateDirectory(Directory);

                // Write then rename, so a parallel reader or a crash never sees a half-written entry.
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, value, Encoding.UTF8);
                File.Move(temp, path, overwrite: true);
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

    /// <summary>WHY a hash: keys are URLs with characters that aren't valid in file names.</summary>
    private string PathFor(string key) =>
        Path.Combine(Directory, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".html");
}
