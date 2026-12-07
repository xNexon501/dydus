namespace Dydus.Core.Tests;

public class CrashLogTests
{
    private static IOException Thrown()
    {
        try
        {
            try
            {
                throw new InvalidOperationException("inner problem");
            }
            catch (InvalidOperationException ex)
            {
                throw new IOException("outer problem", ex);
            }
        }
        catch (IOException ex)
        {
            return ex;
        }
    }

    [Fact]
    public void Format_HasTimeVersionWindowsAndEveryException()
    {
        string text = CrashLog.Format(Thrown(), new DateTimeOffset(2026, 12, 7, 13, 5, 9, 42, TimeSpan.FromHours(1)), "0.1.0", "10.0.26300.0", "dydus-notifier");

        Assert.Contains("Time (UTC): 2026-12-07 12:05:09.042\n", text, StringComparison.Ordinal);
        Assert.Contains("Program: dydus-notifier\n", text, StringComparison.Ordinal);
        Assert.Contains("Version: 0.1.0\n", text, StringComparison.Ordinal);
        Assert.Contains("Windows: 10.0.26300.0\n", text, StringComparison.Ordinal);
        Assert.Contains("System.IO.IOException: outer problem", text, StringComparison.Ordinal);
        Assert.Contains("System.InvalidOperationException: inner problem", text, StringComparison.Ordinal);
        Assert.Contains(nameof(Thrown), text, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', text);
    }

    [Fact]
    public void FileName_UtcTime_SortsByAge() =>
        Assert.Equal("crash-20261207-120509-042.txt", CrashLog.FileName(new DateTimeOffset(2026, 12, 7, 13, 5, 9, 42, TimeSpan.FromHours(1))));

    [Fact]
    public void Write_CreatesTheFolder_KeepsTheNewestFiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        string logs = Path.Combine(dir, "logs");
        try
        {
            string? path = CrashLog.Write(() => logs, Thrown(), "test");
            Assert.NotNull(path);
            Assert.Contains("outer problem", File.ReadAllText(path), StringComparison.Ordinal);

            for (int i = 0; i < CrashLog.Kept + 2; i++)
            {
                File.WriteAllText(Path.Combine(logs, $"crash-20200101-000000-{i:000}.txt"), "old");
            }

            File.WriteAllText(Path.Combine(logs, "notes.txt"), "not a crash file");
            CrashLog.Prune(logs, CrashLog.Kept);

            var left = Directory.GetFiles(logs, "crash-*.txt").Select(Path.GetFileName).ToList();
            Assert.Equal(CrashLog.Kept, left.Count);
            Assert.Contains(Path.GetFileName(path), left);
            Assert.DoesNotContain("crash-20200101-000000-000.txt", left);
            Assert.True(File.Exists(Path.Combine(logs, "notes.txt")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Write_NeverThrows() =>
        Assert.Null(CrashLog.Write(() => throw new UnauthorizedAccessException("no folder"), Thrown(), "test"));
}
