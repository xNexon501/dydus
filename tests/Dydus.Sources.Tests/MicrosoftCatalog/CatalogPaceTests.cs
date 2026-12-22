using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class CatalogPaceTests
{
    private const string UrlA = "https://www.catalog.update.microsoft.com/Search.aspx?q=a";
    private const string UrlB = "https://www.catalog.update.microsoft.com/Search.aspx?q=b";

    private sealed class Clock
    {
        public DateTime Now { get; set; } = new(2026, 12, 22, 6, 0, 0, DateTimeKind.Utc);
    }

    [Fact]
    public void Block_EndsByItself()
    {
        var clock = new Clock();
        var pace = new CatalogPace(utcNow: () => clock.Now);
        Assert.Equal(TimeSpan.Zero, pace.BlockedFor);

        pace.Block();
        clock.Now += TimeSpan.FromMinutes(2);
        Assert.Equal(CatalogPace.BlockDuration - TimeSpan.FromMinutes(2), pace.BlockedFor);
        Assert.Equal(pace.BlockedFor, pace.RetryIn);

        clock.Now += CatalogPace.BlockDuration;
        Assert.Equal(TimeSpan.Zero, pace.BlockedFor);
    }

    [Fact]
    public void ClockSetBack_DoesNotKeepTheBlock()
    {
        var clock = new Clock();
        var pace = new CatalogPace(utcNow: () => clock.Now);
        pace.Block();

        clock.Now -= TimeSpan.FromDays(1);

        Assert.Equal(TimeSpan.Zero, pace.BlockedFor);
    }

    [Fact]
    public void MarkBusy_SkipsOnlyAfterASecondRoundLater()
    {
        var clock = new Clock();
        var pace = new CatalogPace(utcNow: () => clock.Now);

        Assert.False(pace.MarkBusy(UrlA));

        // The same moment again (two devices with this ID): not a second round.
        Assert.False(pace.MarkBusy(UrlA));
        Assert.False(pace.IsSkipped(UrlA));

        clock.Now += CatalogPace.BlockDuration;
        Assert.True(pace.MarkBusy(UrlA));
        Assert.True(pace.IsSkipped(UrlA));
        Assert.False(pace.IsSkipped(UrlB));

        clock.Now += CatalogPace.SkipDuration;
        Assert.False(pace.IsSkipped(UrlA));
    }

    [Fact]
    public void MarkAnswered_ForgetsTheBusyRound()
    {
        var clock = new Clock();
        var pace = new CatalogPace(utcNow: () => clock.Now);
        pace.MarkBusy(UrlA);
        pace.MarkAnswered(UrlA);
        clock.Now += CatalogPace.BlockDuration;

        Assert.False(pace.MarkBusy(UrlA));
    }

    [Fact]
    public void RetryIn_WaitsForBusyRequestsWithoutABlock()
    {
        var clock = new Clock();
        var pace = new CatalogPace(utcNow: () => clock.Now);
        Assert.Equal(TimeSpan.Zero, pace.RetryIn);

        pace.MarkBusy(UrlA);
        clock.Now += TimeSpan.FromMinutes(1);
        pace.MarkBusy(UrlB);

        // Asked for again at once, they would only get the same busy pages; other requests can go out.
        Assert.Equal(CatalogPace.BlockDuration, pace.RetryIn);
        Assert.Equal(TimeSpan.Zero, pace.BlockedFor);

        clock.Now += CatalogPace.BlockDuration;
        Assert.Equal(TimeSpan.Zero, pace.RetryIn);
    }

    [Fact]
    public void State_IsSharedThroughTheFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "pace.txt");
        var clock = new Clock();
        try
        {
            var first = new CatalogPace(path, () => clock.Now);
            first.MarkBusy(UrlA);
            first.Skip(UrlB);
            first.Block();

            var second = new CatalogPace(path, () => clock.Now);
            Assert.Equal(CatalogPace.BlockDuration, second.BlockedFor);
            Assert.True(second.IsSkipped(UrlB));

            clock.Now += CatalogPace.BlockDuration;
            Assert.True(new CatalogPace(path, () => clock.Now).MarkBusy(UrlA));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("request 639021312000000000\nrequest 639021312000000001")]
    [InlineData("garbage\nblocked-until x\nblocked-until 99999999999999999999\nskip-until 639021312000000000 https://evil.example/")]
    [InlineData("")]
    public void OldOrDamagedFile_StartsFree(string content)
    {
        string path = Path.Combine(Path.GetTempPath(), "dydus-test-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(path, content);

            var pace = new CatalogPace(path, () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            Assert.Equal(TimeSpan.Zero, pace.BlockedFor);
            Assert.False(pace.IsSkipped("https://evil.example/"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ManyBusyRequests_KeepTheFileSmall()
    {
        string path = Path.Combine(Path.GetTempPath(), "dydus-test-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            var clock = new Clock();
            var pace = new CatalogPace(path, () => clock.Now);
            for (int i = 0; i < 150; i++)
            {
                clock.Now += TimeSpan.FromMilliseconds(1);
                pace.Skip($"{UrlA}{i}");
                pace.MarkBusy($"{UrlB}{i}");
            }

            Assert.InRange(new FileInfo(path).Length, 1, 64 * 1024);
            Assert.True(new CatalogPace(path, () => clock.Now).IsSkipped($"{UrlA}149"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
