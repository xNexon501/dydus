using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class CatalogQuotaTests
{
    private sealed class Clock
    {
        public DateTime Now { get; set; } = new(2026, 11, 29, 6, 0, 0, DateTimeKind.Utc);
    }

    [Fact]
    public void Budget_RefillsAsTheWindowSlides()
    {
        var clock = new Clock();
        var quota = new CatalogQuota(utcNow: () => clock.Now);

        for (int i = 0; i < CatalogQuota.MaxRequests; i++)
        {
            Assert.True(quota.TryTake());
            clock.Now += TimeSpan.FromSeconds(1);
        }

        Assert.False(quota.TryTake());
        Assert.Equal(0, quota.Remaining);

        // The first request leaves the window 5 minutes after it was sent, freeing one slot.
        clock.Now = new DateTime(2026, 11, 29, 6, 5, 0, DateTimeKind.Utc);
        Assert.Equal(1, quota.Remaining);
        Assert.True(quota.TryTake());
        Assert.False(quota.TryTake());
    }

    [Fact]
    public void UntilFull_WaitsForTheLastRequestToLeaveTheWindow()
    {
        var clock = new Clock();
        var quota = new CatalogQuota(utcNow: () => clock.Now);
        Assert.Equal(TimeSpan.Zero, quota.UntilFull);

        Assert.True(quota.TryTake());
        clock.Now += TimeSpan.FromSeconds(30);
        Assert.True(quota.TryTake());

        Assert.Equal(CatalogQuota.Window, quota.UntilFull);
        clock.Now += TimeSpan.FromMinutes(4);
        Assert.Equal(TimeSpan.FromMinutes(1), quota.UntilFull);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(TimeSpan.Zero, quota.UntilFull);
        Assert.Equal(CatalogQuota.MaxRequests, quota.Remaining);
    }

    [Fact]
    public void UntilFull_ClockSetBack_WaitsAtMostOneWindow()
    {
        var clock = new Clock();
        var quota = new CatalogQuota(utcNow: () => clock.Now);
        Assert.True(quota.TryTake());

        clock.Now -= TimeSpan.FromMinutes(4);

        Assert.Equal(CatalogQuota.Window, quota.UntilFull);
    }

    [Fact]
    public void UntilFull_CountsABusyBlock()
    {
        var clock = new Clock();
        var quota = new CatalogQuota(utcNow: () => clock.Now);

        quota.MarkBusy();
        clock.Now += TimeSpan.FromMinutes(2);

        Assert.Equal(TimeSpan.FromMinutes(3), quota.UntilFull);
    }

    [Fact]
    public void UntilNext_WaitsForTheOldestRequestToLeaveTheWindow()
    {
        var clock = new Clock();
        var quota = new CatalogQuota(utcNow: () => clock.Now);
        for (int i = 0; i < CatalogQuota.MaxRequests; i++)
        {
            Assert.Equal(TimeSpan.Zero, quota.UntilNext);
            Assert.True(quota.TryTake());
            clock.Now += TimeSpan.FromSeconds(10);
        }

        // The first request was sent 180 s ago; one slot frees when it is 5 minutes old, not when all are.
        Assert.Equal(TimeSpan.FromSeconds(120), quota.UntilNext);
        Assert.True(quota.UntilFull > quota.UntilNext);

        clock.Now += quota.UntilNext;
        Assert.Equal(TimeSpan.Zero, quota.UntilNext);
        Assert.True(quota.TryTake());
        Assert.Equal(TimeSpan.FromSeconds(10), quota.UntilNext);
    }

    [Fact]
    public void UntilNext_CountsABusyBlock()
    {
        var clock = new Clock();
        var quota = new CatalogQuota(utcNow: () => clock.Now);

        quota.MarkBusy();
        clock.Now += TimeSpan.FromMinutes(1);

        Assert.Equal(TimeSpan.FromMinutes(4), quota.UntilNext);
    }

    [Fact]
    public void UntilNext_ClockSetBack_WaitsAtMostOneWindow()
    {
        var clock = new Clock();
        var quota = new CatalogQuota(utcNow: () => clock.Now);
        quota.MarkBusy();

        clock.Now -= TimeSpan.FromMinutes(4);

        Assert.Equal(CatalogQuota.Window, quota.UntilNext);
    }

    [Fact]
    public void Busy_BlocksForAFullWindow()
    {
        var clock = new Clock();
        var quota = new CatalogQuota(utcNow: () => clock.Now);

        quota.MarkBusy();
        clock.Now += CatalogQuota.Window - TimeSpan.FromSeconds(1);
        Assert.False(quota.TryTake());

        clock.Now += TimeSpan.FromSeconds(1);
        Assert.True(quota.TryTake());
    }

    private const string UrlA = "https://www.catalog.update.microsoft.com/Search.aspx?q=A";
    private const string UrlB = "https://www.catalog.update.microsoft.com/Search.aspx?q=B";

    [Fact]
    public void Busy_SameUrlTwiceInARow_IsSkippedForADay()
    {
        var clock = new Clock();
        var quota = new CatalogQuota(utcNow: () => clock.Now);

        Assert.False(quota.MarkBusy(UrlA));
        Assert.False(quota.IsSkipped(UrlA));

        clock.Now += CatalogQuota.Window;
        Assert.True(quota.MarkBusy(UrlA));
        Assert.True(quota.IsSkipped(UrlA));
        Assert.False(quota.IsSkipped(UrlB));

        clock.Now += CatalogQuota.SkipDuration;
        Assert.False(quota.IsSkipped(UrlA));

        // After the skip ends the URL needs two busy pages in a row again.
        Assert.False(quota.MarkBusy(UrlA));
    }

    [Fact]
    public void Busy_OtherUrlInBetween_IsNotASkip()
    {
        var quota = new CatalogQuota();

        quota.MarkBusy(UrlA);
        quota.MarkBusy(UrlB);

        Assert.False(quota.MarkBusy(UrlA));
        Assert.False(quota.IsSkipped(UrlA));
    }

    [Fact]
    public void Busy_AnswerInBetween_IsNotASkip()
    {
        var quota = new CatalogQuota();

        quota.MarkBusy(UrlA);
        quota.MarkAnswered(UrlA);

        Assert.False(quota.MarkBusy(UrlA));
        Assert.False(quota.IsSkipped(UrlA));
    }

    [Fact]
    public void Busy_UrlsAreRememberedAcrossRuns()
    {
        string path = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"), "quota.txt");
        try
        {
            var clock = new Clock();
            new CatalogQuota(path, () => clock.Now).MarkBusy(UrlA);

            clock.Now += CatalogQuota.Window;
            Assert.True(new CatalogQuota(path, () => clock.Now).MarkBusy(UrlA));

            clock.Now += CatalogQuota.Window;
            var third = new CatalogQuota(path, () => clock.Now);
            Assert.True(third.IsSkipped(UrlA));
            Assert.Equal(CatalogQuota.MaxRequests, third.Remaining);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void State_IsSharedWithTheNextRun()
    {
        string path = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"), "quota.txt");
        try
        {
            var clock = new Clock();
            var first = new CatalogQuota(path, () => clock.Now);
            Assert.True(first.TryTake());
            Assert.True(first.TryTake());

            var second = new CatalogQuota(path, () => clock.Now);
            Assert.Equal(CatalogQuota.MaxRequests - 2, second.Remaining);

            second.MarkBusy();
            Assert.Equal(0, new CatalogQuota(path, () => clock.Now).Remaining);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void State_FromAClockSetBackIsIgnored()
    {
        string path = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"), "quota.txt");
        try
        {
            var clock = new Clock();
            var first = new CatalogQuota(path, () => clock.Now);
            while (first.TryTake())
            {
            }

            first.MarkBusy();

            // A day earlier: entries "from the future" must not lock the catalog out.
            clock.Now -= TimeSpan.FromDays(1);
            Assert.Equal(CatalogQuota.MaxRequests, new CatalogQuota(path, () => clock.Now).Remaining);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void State_GarbageFileMeansFullBudget()
    {
        string dir = Path.Combine(Path.GetTempPath(), "Dydus.Tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "quota.txt");
        try
        {
            Directory.CreateDirectory(dir);
            long later = (DateTime.UtcNow + TimeSpan.FromHours(1)).Ticks;
            File.WriteAllLines(path,
            [
                "request x", "blocked-until -5", "nonsense", "request 99999999999999999999",
                $"skip-until {later} https://evil.example/Search.aspx?q=A", $"skip-until {later}", "skip-until x " + UrlA,
            ]);

            var quota = new CatalogQuota(path);
            Assert.Equal(CatalogQuota.MaxRequests, quota.Remaining);
            Assert.False(quota.IsSkipped("https://evil.example/Search.aspx?q=A"));
            Assert.False(quota.IsSkipped(UrlA));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
