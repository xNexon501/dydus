using System.Globalization;
using System.Text;

namespace Dydus.Core.Logging;

/// <summary>What a log file is about. Every kind but <see cref="Crash"/> is one operation of the app.</summary>
public enum LogKind
{
    Check,
    GraphicsCheck,
    Update,
    GraphicsUpdate,
    Rollback,
    Cleanup,
    Fix,
    Crash,

    /// <summary>Drivers downloaded into an offline folder for another PC.</summary>
    OfflineDownload,

    /// <summary>The PC's drivers saved into a folder before a Windows reinstall.</summary>
    Backup,

    /// <summary>Advanced options of a graphics card, changed without a driver install.</summary>
    GraphicsOptions,

    /// <summary>The installed DYDUŚ updating itself.</summary>
    AppUpdate,

    /// <summary>The portable DYDUŚ installing itself.</summary>
    AppInstall,
}

/// <summary>How an operation ended.</summary>
public enum LogResult
{
    Succeeded,

    /// <summary>The operation failed, or every part of it did.</summary>
    Failed,

    /// <summary>Some parts of it worked and some did not, e.g. seven of nine drivers installed.</summary>
    Partly,

    Cancelled,

    /// <summary>It goes on after the app has closed; the app's next start completes the log (<see cref="LogFiles.Complete"/>).</summary>
    Unfinished,
}

/// <summary>
/// The lines of one operation (a check, an update, a rollback...). Lines are English, like the CLI's: they are
/// technical diagnostics a user pastes into a bug report. Lines may come from any thread.
/// </summary>
public sealed class RunLog
{
    /// <summary>WHY a limit: a long check with many catalog requests must not grow the log (and its file) forever.</summary>
    public const int MaxLines = 2000;

    private readonly Lock _lock = new();
    private readonly Queue<string> _lines = new();
    private readonly TimeProvider _time;
    private readonly long _startedAt;
    private int _dropped;
    private bool _ended;

    public RunLog(LogKind kind, DateTimeOffset startedUtc, TimeProvider? time = null)
    {
        if (kind == LogKind.Crash)
        {
            throw new ArgumentOutOfRangeException(nameof(kind), "A crash file is written by CrashLog.");
        }

        Kind = kind;
        Started = startedUtc;
        _time = time ?? TimeProvider.System;
        _startedAt = _time.GetTimestamp();
    }

    public LogKind Kind { get; }

    public DateTimeOffset Started { get; }

    /// <summary>For an update or install of DYDUŚ: the version the installer brings. In the header, for the start that completes the log.</summary>
    public string? Installs { get; set; }

    /// <summary>The file this log was saved to; a later save writes the same file again. Null before the first save.</summary>
    public string? Path { get; internal set; }

    /// <summary>The lines, oldest first, with a note when the oldest ones were dropped.</summary>
    public string Text
    {
        get
        {
            lock (_lock)
            {
                string lines = string.Join('\n', _lines);
                return _dropped > 0 ? string.Create(CultureInfo.InvariantCulture, $"({_dropped} earlier lines left out)\n{lines}") : lines;
            }
        }
    }

    /// <summary>
    /// The lines from number <paramref name="next"/> on (the first line ever added is number 0). WHY: a screen that shows a
    /// running log adds what is new; taking the whole text again for each line made a long check slow and lost the selection.
    /// </summary>
    /// <returns>The lines, the number of the first one still kept, and the number the next line will get.</returns>
    public (IReadOnlyList<string> Lines, int First, int Next) Since(int next)
    {
        lock (_lock)
        {
            return ([.. _lines.Skip(Math.Max(0, next - _dropped))], _dropped, _dropped + _lines.Count);
        }
    }

    /// <summary>Raised after a line was added, on the thread that added it.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Raised after the log was saved to <see cref="Path"/>, on the thread that saved it. WHY: a run's screen offers
    /// "Show log" only once there is a file to show.
    /// </summary>
    public event EventHandler? Saved;

    /// <summary>Adds a line with the local time in front.</summary>
    public void Line(string text) => Line(text, DateTimeOffset.Now);

    /// <summary>Adds a line with the time of <paramref name="localNow"/> in front.</summary>
    public void Line(string text, DateTimeOffset localNow)
    {
        ArgumentNullException.ThrowIfNull(text);
        string line = Stamped(text, localNow);
        lock (_lock)
        {
            _lines.Enqueue(line);
            while (_lines.Count > MaxLines)
            {
                _lines.Dequeue();
                _dropped++;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    internal static string Stamped(string text, DateTimeOffset localNow) =>
        string.Create(CultureInfo.InvariantCulture, $"{localNow:HH:mm:ss}  {text.ReplaceLineEndings("\n")}");

    /// <summary>
    /// The line that says how long the operation took. Only the first call adds one: a check's log is saved again when
    /// background rounds add to it, long after the check has ended. WHY not from the header's two times: they are the PC's
    /// clock, which can be set in between.
    /// </summary>
    /// <param name="parts">What the time went to.</param>
    public void End(string? parts = null)
    {
        lock (_lock)
        {
            if (_ended)
            {
                return;
            }

            _ended = true;
        }

        Line($"Time: {Seconds(_time.GetElapsedTime(_startedAt))} in total{(parts is null ? "" : $". {parts}")}");
    }

    /// <summary>A duration as logs write it, e.g. <c>201.3 s</c>.</summary>
    public static string Seconds(TimeSpan time) => string.Create(CultureInfo.InvariantCulture, $"{time.TotalSeconds:0.0} s");

    internal void OnSaved() => Saved?.Invoke(this, EventArgs.Empty);

    /// <summary>The file's text: a header (kind, times, version, Windows, result, summary), then the lines.</summary>
    /// <param name="appStart">When the app was started and how long its window took; null when not known.</param>
    public string Format(LogResult result, string summary, DateTimeOffset finishedUtc, string version, string windowsVersion, string? appStart = null)
    {
        ArgumentNullException.ThrowIfNull(summary);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{ProductInfo.Name} log: {LogFiles.Token(Kind)}\n");
        text.Append(CultureInfo.InvariantCulture, $"Started (UTC): {Started.UtcDateTime:yyyy-MM-dd HH:mm:ss}\n");
        text.Append(CultureInfo.InvariantCulture, $"{LogFiles.FinishedLabel}{finishedUtc.UtcDateTime.ToString(LogFiles.HeaderTimeFormat, CultureInfo.InvariantCulture)}\n");
        text.Append(CultureInfo.InvariantCulture, $"Version: {version}\n");
        if (Installs is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"{LogFiles.InstallsLabel}{Installs}\n");
        }

        text.Append(CultureInfo.InvariantCulture, $"Windows: {windowsVersion}\n");
        if (appStart is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"App started (UTC): {appStart}\n");
        }

        text.Append(CultureInfo.InvariantCulture, $"{LogFiles.ResultLabel}{LogFiles.Token(result)}\n");
        text.Append(CultureInfo.InvariantCulture, $"{LogFiles.SummaryLabel}{summary.ReplaceLineEndings(" ")}\n\n");
        text.Append(Text);
        text.Append('\n');
        return text.ToString();
    }
}
