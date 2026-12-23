using Dydus.Core.Background;
using Dydus.Core.Logging;

namespace Dydus.Core.Tests.Logging;

public sealed class LogFilesTests : IDisposable
{
    private static readonly DateTimeOffset _started = new(2026, 12, 9, 14, 30, 5, 123, TimeSpan.Zero);

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("dydus-logs-");

    public void Dispose() => _folder.Delete(recursive: true);

    [Theory]
    [InlineData(LogKind.Check, "check-20261209-143005-123.txt")]
    [InlineData(LogKind.GraphicsCheck, "gpu-check-20261209-143005-123.txt")]
    [InlineData(LogKind.Update, "update-20261209-143005-123.txt")]
    [InlineData(LogKind.GraphicsUpdate, "gpu-update-20261209-143005-123.txt")]
    [InlineData(LogKind.Rollback, "rollback-20261209-143005-123.txt")]
    [InlineData(LogKind.Cleanup, "cleanup-20261209-143005-123.txt")]
    [InlineData(LogKind.Fix, "fix-20261209-143005-123.txt")]
    [InlineData(LogKind.Crash, "crash-20261209-143005-123.txt")]
    [InlineData(LogKind.OfflineDownload, "offline-download-20261209-143005-123.txt")]
    [InlineData(LogKind.Backup, "backup-20261209-143005-123.txt")]
    [InlineData(LogKind.GraphicsOptions, "gpu-options-20261209-143005-123.txt")]
    [InlineData(LogKind.AppUpdate, "app-update-20261209-143005-123.txt")]
    [InlineData(LogKind.AppInstall, "app-install-20261209-143005-123.txt")]
    public void FileName_RoundTrips(LogKind kind, string name)
    {
        Assert.Equal(name, LogFiles.FileName(kind, _started.ToOffset(TimeSpan.FromHours(1))));
        Assert.True(LogFiles.TryParseName(name, out var parsedKind, out var parsedTime));
        Assert.Equal(kind, parsedKind);
        Assert.Equal(_started, parsedTime);
    }

    [Fact]
    public void TryParseName_ReadsCrashLogNames()
    {
        Assert.True(LogFiles.TryParseName(CrashLog.FileName(_started), out var kind, out var time));
        Assert.Equal(LogKind.Crash, kind);
        Assert.Equal(_started, time);
    }

    [Theory]
    [InlineData("check.txt")]
    [InlineData("check-20261209-143005.txt")]
    [InlineData("check-20261209-143005-123.log")]
    [InlineData("check-20261309-143005-123.txt")]
    [InlineData("other-20261209-143005-123.txt")]
    [InlineData("check-20261209-143005-123.txt.bak")]
    [InlineData("xcheck-20261209-143005-123.txt")]
    public void TryParseName_RefusesOtherNames(string name) =>
        Assert.False(LogFiles.TryParseName(name, out _, out _));

    [Fact]
    public void RunLog_RefusesCrashKind() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new RunLog(LogKind.Crash, _started));

    [Fact]
    public void Line_HasLocalTimeAndOneLineEnding()
    {
        var log = new RunLog(LogKind.Update, _started);
        log.Line("first\r\nsecond", new DateTimeOffset(2026, 12, 9, 15, 31, 2, TimeSpan.FromHours(1)));

        Assert.Equal("15:31:02  first\nsecond", log.Text);
    }

    [Fact]
    public void Line_DropsTheOldestOverTheLimitAndSaysSo()
    {
        var log = new RunLog(LogKind.Check, _started);
        var time = new DateTimeOffset(2026, 12, 9, 15, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < RunLog.MaxLines + 3; i++)
        {
            log.Line($"line {i}", time);
        }

        string[] lines = log.Text.Split('\n');
        Assert.Equal("(3 earlier lines left out)", lines[0]);
        Assert.Equal("15:00:00  line 3", lines[1]);
        Assert.Equal(RunLog.MaxLines + 1, lines.Length);
    }

    [Fact]
    public void Line_RaisesChanged()
    {
        var log = new RunLog(LogKind.Fix, _started);
        int raised = 0;
        log.Changed += (_, _) => raised++;
        log.Line("x");

        Assert.Equal(1, raised);
    }

    [Fact]
    public void Format_HasTheHeaderThenTheLines()
    {
        var log = new RunLog(LogKind.GraphicsUpdate, _started);
        log.Line("Installing", new DateTimeOffset(2026, 12, 9, 15, 31, 2, TimeSpan.Zero));

        string text = log.Format(LogResult.Failed, "1 failed\nof 1", _started.AddMinutes(2), "0.1.0", "10.0.26300.0");

        Assert.Equal(
            "DYDUŚ log: gpu-update\n"
            + "Started (UTC): 2026-12-09 14:30:05\n"
            + "Finished (UTC): 2026-12-09 14:32:05\n"
            + "Version: 0.1.0\n"
            + "Windows: 10.0.26300.0\n"
            + "Result: failed\n"
            + "Summary: 1 failed of 1\n"
            + "\n"
            + "15:31:02  Installing\n",
            text);
    }

    private sealed class Clock : TimeProvider
    {
        public long Ticks { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public void End_SaysHowLongItTook_OnlyOnce()
    {
        var clock = new Clock();
        var log = new RunLog(LogKind.Check, _started, clock);
        clock.Ticks = TimeSpan.FromSeconds(14.23).Ticks;
        log.End("Partly at the same time: scan 0.4 s");
        clock.Ticks = TimeSpan.FromMinutes(9).Ticks;
        log.End();

        Assert.EndsWith("  Time: 14.2 s in total. Partly at the same time: scan 0.4 s", log.Text, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', log.Text);
    }

    [Fact]
    public void End_WithoutParts_HasTheTotalOnly()
    {
        var log = new RunLog(LogKind.Fix, _started, new Clock());
        log.End();

        Assert.EndsWith("  Time: 0.0 s in total", log.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(LogResult.Succeeded)]
    [InlineData(LogResult.Failed)]
    [InlineData(LogResult.Partly)]
    [InlineData(LogResult.Cancelled)]
    [InlineData(LogResult.Unfinished)]
    public void ParseResult_ReadsWhatFormatWrote(LogResult result)
    {
        string text = new RunLog(LogKind.Cleanup, _started).Format(result, "s", _started, "0.1.0", "10.0", "2026-12-09 14:29:00, window after 1.9 s");
        Assert.Contains("\nApp started (UTC): 2026-12-09 14:29:00, window after 1.9 s\nResult: ", text, StringComparison.Ordinal);

        Assert.Equal(result, LogFiles.ParseResult(text));
    }

    [Fact]
    public void ParseResult_IgnoresLinesBelowTheHeader() =>
        Assert.Null(LogFiles.ParseResult("DYDUŚ log: fix\n\nResult: failed\n"));

    [Fact]
    public void ParseResult_UnknownTokenIsNull() =>
        Assert.Null(LogFiles.ParseResult("DYDUŚ log: fix\nResult: exploded\n\n"));

    [Fact]
    public void Write_FirstTimeANewFileThenTheSameFileAgain()
    {
        var log = new RunLog(LogKind.Check, _started);
        log.Line("one");

        string? first = Write(log, LogResult.Succeeded);
        log.Line("two");
        string? second = Write(log, LogResult.Failed);

        Assert.Equal(Path.Combine(_folder.FullName, "check-20261209-143005-123.txt"), first);
        Assert.Equal(first, second);
        Assert.Equal(first, log.Path);
        string text = File.ReadAllText(first!);
        Assert.Contains("Result: failed\n", text, StringComparison.Ordinal);
        Assert.Contains("  two\n", text, StringComparison.Ordinal);
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public void Write_KeepsAnEarlierLogWithTheSameNameAndTakesTheNextMillisecond()
    {
        File.WriteAllText(Path.Combine(_folder.FullName, "fix-20261209-143005-123.txt"), "earlier");
        var log = new RunLog(LogKind.Fix, _started);

        string? path = Write(log, LogResult.Succeeded);

        Assert.Equal(Path.Combine(_folder.FullName, "fix-20261209-143005-124.txt"), path);
        Assert.Equal("earlier", File.ReadAllText(Path.Combine(_folder.FullName, "fix-20261209-143005-123.txt")));
        Assert.Equal(path, Write(log, LogResult.Failed));
    }

    [Fact]
    public void Write_RaisesSavedWithThePathSetOnlyWhenWritten()
    {
        var log = new RunLog(LogKind.Cleanup, _started);
        string? pathWhenRaised = null;
        int raised = 0;
        log.Saved += (_, _) =>
        {
            raised++;
            pathWhenRaised = log.Path;
        };

        Assert.Null(LogFiles.Write(() => throw new UnauthorizedAccessException("no"), log, LogResult.Succeeded, "", _started, "0.1.0", "10.0"));
        Assert.Equal(0, raised);

        string? path = Write(log, LogResult.Succeeded);
        Assert.Equal(1, raised);
        Assert.Equal(path, pathWhenRaised);
    }

    [Fact]
    public void Write_ASavedHandlerThatThrowsStillReturnsThePath()
    {
        var log = new RunLog(LogKind.Update, _started);
        log.Saved += (_, _) => throw new InvalidOperationException("handler bug");

        string? path = Write(log, LogResult.Succeeded);

        Assert.NotNull(path);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void Write_AgainWhileTheFileIsOpenForReadingStillSavesIt()
    {
        var log = new RunLog(LogKind.Check, _started);
        log.Line("one");
        string path = Write(log, LogResult.Succeeded)!;

        // Opened like the Logs tab opens it. Windows refuses to move a file over it, so this is the in-place fallback.
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            log.Line("two");
            Assert.Equal(path, Write(log, LogResult.Failed));
        }

        string text = File.ReadAllText(path);
        Assert.Contains("Result: failed\n", text, StringComparison.Ordinal);
        Assert.Contains("  two\n", text, StringComparison.Ordinal);
        Assert.Single(_folder.GetFiles());
    }

    [Fact]
    public void Write_NeverThrows()
    {
        Assert.Null(LogFiles.Write(() => throw new UnauthorizedAccessException("no"), new RunLog(LogKind.Fix, _started), LogResult.Succeeded, "", _started, "0.1.0", "10.0"));
    }

    [Fact]
    public void Complete_EndsAnUnfinishedLog()
    {
        var log = new RunLog(LogKind.AppUpdate, _started) { Installs = "0.2.0" };
        log.Line("Result: not the header's", _started);
        string path = Write(log, LogResult.Unfinished)!;
        AppVersion? asked = null;

        bool changed = LogFiles.Complete(
            path,
            version =>
            {
                asked = version;
                return (LogResult.Failed, "it did\nnot go in", "Setup says:\r\nno");
            },
            _started.AddMinutes(3));

        Assert.True(changed);
        Assert.Equal(AppVersion.Parse("0.2.0"), asked);
        string text = File.ReadAllText(path);
        Assert.Equal((LogResult.Failed, new DateTimeOffset(2026, 12, 9, 14, 33, 5, TimeSpan.Zero)), (LogFiles.ParseResult(text), LogFiles.ParseFinished(text)));
        Assert.Contains("\nStarted (UTC): 2026-12-09 14:30:05\n", text, StringComparison.Ordinal);
        Assert.Contains("\nSummary: it did not go in\n\n14:30:05  Result: not the header's\n", text, StringComparison.Ordinal);
        Assert.EndsWith("\n14:33:05  it did not go in\n\nSetup says:\nno\n", text, StringComparison.Ordinal);
        Assert.False(LogFiles.Complete(path, _ => (LogResult.Succeeded, "again", null), _started.AddMinutes(9)));
        Assert.Equal(text, File.ReadAllText(path));
    }

    [Fact]
    public void Complete_NotKnownHowItEnded_LeavesTheFile()
    {
        string path = Write(new RunLog(LogKind.AppInstall, _started), LogResult.Unfinished)!;
        string text = File.ReadAllText(path);

        Assert.False(LogFiles.Complete(path, _ => null, _started.AddMinutes(3)));
        Assert.Equal(text, File.ReadAllText(path));
    }

    [Fact]
    public void Write_KeepsTheNewestLogsAndEveryCrashFile()
    {
        for (int i = 0; i < LogFiles.Kept + 2; i++)
        {
            Write(new RunLog(i % 2 == 0 ? LogKind.Check : LogKind.Update, _started.AddMinutes(i)), LogResult.Succeeded);
        }

        File.WriteAllText(Path.Combine(_folder.FullName, CrashLog.FileName(_started.AddDays(-1))), "crash");
        File.WriteAllText(Path.Combine(_folder.FullName, "notes.txt"), "not ours");
        Write(new RunLog(LogKind.Fix, _started.AddHours(5)), LogResult.Succeeded);

        var names = _folder.GetFiles().Select(f => f.Name).ToList();
        Assert.Equal(LogFiles.Kept + 2, names.Count);
        Assert.Contains("notes.txt", names);
        Assert.Contains(CrashLog.FileName(_started.AddDays(-1)), names);
        Assert.DoesNotContain(LogFiles.FileName(LogKind.Check, _started), names);
        Assert.DoesNotContain(LogFiles.FileName(LogKind.Update, _started.AddMinutes(1)), names);
        Assert.DoesNotContain(LogFiles.FileName(LogKind.Check, _started.AddMinutes(2)), names);
        Assert.Contains(LogFiles.FileName(LogKind.Update, _started.AddMinutes(3)), names);
    }

    [Fact]
    public void List_NewestFirstWithResultsAndOnlyLogFiles()
    {
        Write(new RunLog(LogKind.Update, _started), LogResult.Failed);
        Write(new RunLog(LogKind.Check, _started.AddMinutes(1)), LogResult.Cancelled);
        File.WriteAllText(Path.Combine(_folder.FullName, CrashLog.FileName(_started.AddMinutes(2))), "Dydus crash report\nResult: failed\n");
        File.WriteAllText(Path.Combine(_folder.FullName, "notes.txt"), "not ours");

        var files = LogFiles.List(_folder.FullName, fromNotifier: true);

        Assert.Equal([LogKind.Crash, LogKind.Check, LogKind.Update], files.Select(f => f.Kind));
        Assert.Equal([null, LogResult.Cancelled, LogResult.Failed], files.Select(f => f.Result));
        Assert.All(files, f => Assert.True(f.FromNotifier));
        Assert.Equal(_started.AddMinutes(2), files[0].Time);
    }

    [Fact]
    public void List_MissingFolderIsEmpty() =>
        Assert.Empty(LogFiles.List(Path.Combine(_folder.FullName, "none"), fromNotifier: false));

    [Fact]
    public void Read_CutsAHugeFile()
    {
        string path = Path.Combine(_folder.FullName, "big.txt");
        File.WriteAllText(path, new string('a', LogFiles.MaxReadBytes + 10));

        string text = LogFiles.Read(path);

        Assert.StartsWith(new string('a', LogFiles.MaxReadBytes), text, StringComparison.Ordinal);
        Assert.EndsWith("(The file is larger than 2 MB; only its beginning is shown.)\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_DoesNotSplitACharacterAtTheCut()
    {
        // "Ś" is 2 bytes in UTF-8; placed so the limit falls between them.
        string path = Path.Combine(_folder.FullName, "big.txt");
        File.WriteAllText(path, new string('a', LogFiles.MaxReadBytes - 1) + "Ś" + new string('b', 10));

        string text = LogFiles.Read(path);

        Assert.StartsWith(new string('a', LogFiles.MaxReadBytes - 1) + "\n\n(The file", text, StringComparison.Ordinal);
        Assert.DoesNotContain('�', text);
    }

    [Fact]
    public void Read_ReturnsASmallFileAsItIs()
    {
        string path = Path.Combine(_folder.FullName, "small.txt");
        File.WriteAllText(path, "DYDUŚ log: fix\n");

        Assert.Equal("DYDUŚ log: fix\n", LogFiles.Read(path));
    }

    private string? Write(RunLog log, LogResult result) =>
        LogFiles.Write(() => _folder.FullName, log, result, "summary", log.Started.AddMinutes(1), "0.1.0", "10.0.26300.0");

    [Fact]
    public void OfRun_TheLogThatWasOpenWhenTheEntryWasWritten()
    {
        static DateTimeOffset At(int minute, int second = 0, int ms = 0) => new(2026, 12, 12, 18, minute, second, ms, TimeSpan.Zero);
        static LogFile Log(string name, LogKind kind, DateTimeOffset start, DateTimeOffset? end) => new(name, kind, start, LogResult.Partly, false, end);
        LogFile[] logs =
        [
            Log("first", LogKind.Update, At(1), At(5, 30)),
            Log("check", LogKind.Check, At(1), At(50)),
            Log("card", LogKind.GraphicsUpdate, At(20), At(28)),
            Log("unreadable", LogKind.Update, At(40), null),
        ];

        Assert.Equal("first", LogFiles.OfRun(logs, At(3))?.Path);
        Assert.Equal("first", LogFiles.OfRun(logs, At(5, 30, 700))?.Path);
        Assert.Null(LogFiles.OfRun(logs, At(5, 31)));
        Assert.Equal("card", LogFiles.OfRun(logs, At(20))?.Path);
        Assert.Null(LogFiles.OfRun(logs, At(41)));
        Assert.Null(LogFiles.OfRun(logs, At(0)));
    }

    [Fact]
    public void ParseFinished_ReadsWhatFormatWrote()
    {
        var end = new DateTimeOffset(2026, 12, 12, 19, 30, 15, 400, TimeSpan.FromHours(1));
        string text = new RunLog(LogKind.Update, end.AddMinutes(-3)).Format(LogResult.Succeeded, "x", end, "1", "10");

        Assert.Equal(new DateTimeOffset(2026, 12, 12, 18, 30, 15, TimeSpan.Zero), LogFiles.ParseFinished(text));
        Assert.Null(LogFiles.ParseFinished("DYDUŚ log: update\n\nFinished (UTC): 2026-12-12 18:30:15\n"));
    }
}
