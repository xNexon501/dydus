using System.IO.Compression;
using System.Text;

namespace Dydus.Sources.Tests;

public class ResponseCacheTests
{
    private const string Key = "https://example.test/a";

    private static void WithCache(Action<ResponseCache, string> test)
    {
        string dir = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            test(new ResponseCache(dir, TimeSpan.FromHours(1)), dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static byte[] Gzip(byte[] value)
    {
        var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal))
        {
            gzip.Write(value);
        }

        return packed.ToArray();
    }

    /// <summary>A page like the catalog's: text that packs well, but not to nothing.</summary>
    private static string Page(int rows) =>
        string.Concat(Enumerable.Range(0, rows).Select(i => $"<tr id=\"{i * 7919 % 100003}_R{i}\"><td>Zażółć \U0001F600 {i * 104729 % 99991}</td></tr>\r\n"));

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
    public void Text_ComesBackAsItWas_AndTakesLessSpace() => WithCache((cache, dir) =>
    {
        foreach (string text in (string[])[Page(3000), "x", "\uFEFF<html>\r\n\0</html>\n"])
        {
            cache.Set(Key, text);

            Assert.True(cache.TryGet(Key, out string value));
            Assert.Equal(text, value);
        }

        cache.Set(Key, Page(3000));
        Assert.InRange(new FileInfo(Assert.Single(Directory.GetFiles(dir))).Length, 1, Encoding.UTF8.GetByteCount(Page(3000)) / 2);
    });

    [Fact]
    public void Bytes_ThatDoNotPack_ComeBackAsTheyWere() => WithCache((cache, _) =>
    {
        byte[] value = new byte[300_000];
        new Random(1).NextBytes(value);

        cache.SetBytes(Key, value);

        Assert.Equal(value, cache.GetBytes(Key));
    });

    [Fact]
    public void Entry_AtTheLimit_IsRead_AndOneByteMoreIsNot() => WithCache((cache, _) =>
    {
        cache.SetBytes(Key, new byte[ResponseCache.MaxEntryBytes]);
        Assert.Equal(ResponseCache.MaxEntryBytes, cache.GetBytes(Key)?.LongLength);

        cache.SetBytes(Key, new byte[ResponseCache.MaxEntryBytes + 1]);
        Assert.Null(cache.GetBytes(Key));
        Assert.False(cache.TryGet(Key, out _));
    });

    /// <summary>The cache is a folder the user can write, and a small file can unpack to gigabytes, whatever length it claims.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(1u)]
    [InlineData((uint)ResponseCache.MaxEntryBytes)]
    public void Bomb_IsMissing_AndIsNotUnpacked(uint? claimedLength) => WithCache((cache, dir) =>
    {
        cache.Set(Key, "x");
        byte[] bomb = Gzip(new byte[256 * 1024 * 1024]);
        Assert.InRange(bomb.Length, 1, ResponseCache.MaxEntryBytes);
        if (claimedLength is { } claimed)
        {
            BitConverter.TryWriteBytes(bomb.AsSpan(^4..), claimed);
        }

        File.WriteAllBytes(Assert.Single(Directory.GetFiles(dir)), bomb);
        long before = GC.GetAllocatedBytesForCurrentThread();

        Assert.False(cache.TryGet(Key, out string value));

        Assert.Equal("", value);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 2 * ResponseCache.MaxEntryBytes);
    });

    /// <summary>WHY every length: <see cref="GZipStream"/> itself takes a file that was cut off for a shorter one.</summary>
    [Fact]
    public void Entry_CutOffAnywhere_IsMissing() => WithCache((cache, dir) =>
    {
        cache.Set(Key, Page(20));
        string entry = Assert.Single(Directory.GetFiles(dir));
        byte[] whole = File.ReadAllBytes(entry);
        for (int length = 0; length < whole.Length; length++)
        {
            File.WriteAllBytes(entry, whole[..length]);
            Assert.Null(cache.GetBytes(Key));
        }

        File.WriteAllBytes(entry, whole);
        Assert.True(cache.TryGet(Key, out string value));
        Assert.Equal(Page(20), value);
    });

    [Fact]
    public void DamagedEntry_IsMissing_OrStillTheSame() => WithCache((cache, dir) =>
    {
        cache.Set(Key, Page(20));
        string entry = Assert.Single(Directory.GetFiles(dir));
        byte[] whole = File.ReadAllBytes(entry);

        // The first ten bytes are the header of gzip: its time and system say nothing about the value.
        for (int at = 0; at < whole.Length; at++)
        {
            byte[] damaged = [.. whole];
            damaged[at] ^= 0x10;
            File.WriteAllBytes(entry, damaged);
            if (cache.TryGet(Key, out string value))
            {
                Assert.InRange(at, 0, 9);
                Assert.Equal(Page(20), value);
            }
        }
    });

    [Fact]
    public void RandomBytes_AreMissing() => WithCache((cache, dir) =>
    {
        cache.Set(Key, "x");
        string entry = Assert.Single(Directory.GetFiles(dir));
        var random = new Random(1);
        for (int i = 0; i < 500; i++)
        {
            byte[] bytes = new byte[random.Next(2000)];
            random.NextBytes(bytes);
            if (i % 2 == 0)
            {
                // With a true header, so that the packed part is what is wrong.
                Gzip([1])[..10].AsSpan(0, Math.Min(10, bytes.Length)).CopyTo(bytes);
            }

            File.WriteAllBytes(entry, bytes);
            Assert.Null(cache.GetBytes(Key));
        }
    });

    [Fact]
    public void ExpiredEntry_IsMissing() => WithCache((cache, dir) =>
    {
        cache.Set(Key, "a");
        File.SetLastWriteTimeUtc(Assert.Single(Directory.GetFiles(dir)), DateTime.UtcNow.AddHours(-2));

        Assert.False(cache.TryGet(Key, out _));
    });

    /// <summary>Version 0.9.5 kept the same key as a text file of its own.</summary>
    [Fact]
    public void EntryOfVersion095_IsNotReadAndGoesOnceExpired() => WithCache((cache, dir) =>
    {
        cache.Set(Key, "new");
        string old = Path.ChangeExtension(Assert.Single(Directory.GetFiles(dir)), ".html");
        File.Move(Path.ChangeExtension(old, ".gz"), old);
        File.WriteAllText(old, "<html>old</html>", Encoding.UTF8);
        Assert.False(cache.TryGet(Key, out _));

        new ResponseCache(dir, TimeSpan.FromHours(1)).Set(Key, "new");
        Assert.True(File.Exists(old));

        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        new ResponseCache(dir, TimeSpan.FromHours(1)).Set(Key, "new");
        Assert.False(File.Exists(old));
        Assert.True(cache.TryGet(Key, out string value));
        Assert.Equal("new", value);
    });

    /// <summary>The app and the background check can ask for the same page at the same time.</summary>
    [Fact]
    public void TwoWritersOfOneKey_ReaderGetsAWholeEntryOrNone() => WithCache((first, dir) =>
    {
        string[] pages = [Page(2000), Page(2500)];
        first.Set(Key, pages[0]);
        int hits = 0;
        Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, worker =>
        {
            var cache = new ResponseCache(dir, TimeSpan.FromHours(1));
            for (int i = 0; i < 100; i++)
            {
                if (worker < pages.Length)
                {
                    cache.Set(Key, pages[worker]);
                }
                else if (cache.TryGet(Key, out string value))
                {
                    Assert.Contains(value, pages);
                    Interlocked.Increment(ref hits);
                }
            }
        });

        Assert.True(hits > 0);
        Assert.True(first.TryGet(Key, out string last));
        Assert.Contains(last, pages);
    });

    [Fact]
    public void Set_FirstWrite_DeletesExpiredEntriesOnly()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            string[] extensions = [".gz", ".html", ".tmp"];
            string[] old = [.. extensions.Select(e => Path.Combine(dir, "old" + e))], fresh = [.. extensions.Select(e => Path.Combine(dir, "fresh" + e))];
            string notOurs = Path.Combine(dir, "note.txt");
            foreach (string file in (string[])[.. old, .. fresh, notOurs])
            {
                File.WriteAllText(file, "x");
            }

            foreach (string file in (string[])[.. old, notOurs])
            {
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-2));
            }

            new ResponseCache(dir, TimeSpan.FromHours(1)).Set("https://example.test/a", "a");

            Assert.All(old, file => Assert.False(File.Exists(file)));
            Assert.All(fresh, file => Assert.True(File.Exists(file)));
            Assert.True(File.Exists(notOurs));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
