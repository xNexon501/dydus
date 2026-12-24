namespace Dydus.Sources.Tests;

public class ResponseCacheTests
{
    [Fact]
    public void SetThenGet()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ResponseCache(dir, TimeSpan.FromHours(1));
            Assert.False(cache.TryGet("https://example.test/a", out _));

            cache.Set("https://example.test/a", "<html>a</html>");

            Assert.True(cache.TryGet("https://example.test/a", out string value));
            Assert.Equal("<html>a</html>", value);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>A published hash is of the bytes: no byte order mark is added, and none is taken away.</summary>
    [Fact]
    public void SetBytesThenGetBytes_IsByteForByte()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ResponseCache(dir, TimeSpan.FromHours(1));
            byte[] value = [0xEF, 0xBB, 0xBF, (byte)'<', 0x00, 0xFF];
            Assert.Null(cache.GetBytes("a"));

            cache.SetBytes("a", value);

            Assert.Equal(value, cache.GetBytes("a"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TryGet_EntryLargerThanTheLimit_IsMissing()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ResponseCache(dir, TimeSpan.FromHours(1));
            cache.Set("https://example.test/big", "x");
            string entry = Assert.Single(Directory.GetFiles(dir));

            // The cache is a folder the user can write; an entry the network could never have given is not read.
            using (var file = new FileStream(entry, FileMode.Open, FileAccess.Write))
            {
                file.SetLength(ResponseCache.MaxEntryBytes + 1);
            }

            Assert.False(cache.TryGet("https://example.test/big", out string value));
            Assert.Equal("", value);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Set_FirstWrite_DeletesExpiredEntriesOnly()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            string old = Path.Combine(dir, "old.html"), fresh = Path.Combine(dir, "fresh.html"), notOurs = Path.Combine(dir, "note.txt");
            foreach (string file in (string[])[old, fresh, notOurs])
            {
                File.WriteAllText(file, "x");
            }

            File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(notOurs, DateTime.UtcNow.AddHours(-2));

            new ResponseCache(dir, TimeSpan.FromHours(1)).Set("https://example.test/a", "a");

            Assert.False(File.Exists(old));
            Assert.True(File.Exists(fresh));
            Assert.True(File.Exists(notOurs));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
