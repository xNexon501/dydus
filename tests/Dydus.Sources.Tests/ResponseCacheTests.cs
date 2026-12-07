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
}
