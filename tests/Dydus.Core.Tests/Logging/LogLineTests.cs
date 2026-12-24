using Dydus.Core.Logging;

namespace Dydus.Core.Tests.Logging;

public class LogLineTests
{
    [Theory]
    [InlineData("02:31:25  114 devices found", "02:31:25", "114 devices found")]
    [InlineData("DYDUŚ log: check", null, "DYDUŚ log: check")]
    [InlineData("Started (UTC): 2026-12-24 01:31:23", null, "Started (UTC): 2026-12-24 01:31:23")]
    [InlineData("(12 earlier lines left out)", null, "(12 earlier lines left out)")]
    [InlineData("99:99:99  not a time", null, "99:99:99  not a time")]
    [InlineData("02:31:25", null, "02:31:25")]
    [InlineData("", null, "")]
    public void Parse_TakesTheTimeOff(string line, string? time, string text)
    {
        var parsed = LogLine.Parse(line);

        Assert.Equal(time, parsed.Time);
        Assert.Equal(text, parsed.Text);
    }

    [Theory]
    [InlineData("02:31:25  GET https://www.catalog.update.microsoft.com/Search.aspx?q=PCI", LogTone.Quiet)]
    [InlineData("02:31:25  Update: Realtek Audio: 6.0.1 -> 6.0.2 (Microsoft Update Catalog)", LogTone.Found)]
    [InlineData("02:31:25  Failed: USB Audio Device: the request timed out", LogTone.Problem)]
    [InlineData("02:31:25  Windows Update failed: 0x80072EE2", LogTone.Problem)]
    [InlineData("02:31:25  Warning: could not close the restore point.", LogTone.Problem)]
    [InlineData("02:31:25  Done: 111 devices, 6 with an update, 0 failed", LogTone.Normal)]
    [InlineData("02:31:25  [1/111] MediaTek Wi-Fi 6E", LogTone.Normal)]
    [InlineData("02:31:25  [2] Realtek Audio: 6.0.1 -> 6.0.2  FAILED (the download timed out)", LogTone.Problem)]
    [InlineData("02:31:25  [2] Realtek Audio: 6.0.1 -> 6.0.2  installed", LogTone.Normal)]
    [InlineData("02:31:25  [1] Warning: the add-on ext.inf was not added to the driver store: 5", LogTone.Problem)]
    [InlineData("02:31:25  Done: graphics cards: 1, with an update: 0, 0 failed", LogTone.Normal)]
    public void Parse_KnowsWhatMatters(string line, LogTone tone) => Assert.Equal(tone, LogLine.Parse(line).Tone);

    [Fact]
    public void Since_GivesOnlyTheNewLines()
    {
        var log = new RunLog(LogKind.Check, DateTimeOffset.UnixEpoch);
        log.Line("one");
        log.Line("two");
        var (lines, first, next) = log.Since(0);
        Assert.Equal(2, lines.Count);
        Assert.Equal((0, 2), (first, next));

        log.Line("three");
        (lines, _, next) = log.Since(next);

        Assert.EndsWith("three", Assert.Single(lines), StringComparison.Ordinal);
        Assert.Equal(3, next);
        Assert.Empty(log.Since(next).Lines);
    }

    [Fact]
    public void Since_SaysWhichLinesAreGone()
    {
        var log = new RunLog(LogKind.Check, DateTimeOffset.UnixEpoch);
        for (int i = 0; i < RunLog.MaxLines + 5; i++)
        {
            log.Line($"line {i}");
        }

        var (lines, first, next) = log.Since(3);

        Assert.Equal(RunLog.MaxLines, lines.Count);
        Assert.Equal((5, RunLog.MaxLines + 5), (first, next));
        Assert.EndsWith("line 5", lines[0], StringComparison.Ordinal);
    }
}
