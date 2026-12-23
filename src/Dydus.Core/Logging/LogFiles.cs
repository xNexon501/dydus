using System.Globalization;
using System.Text;
using Dydus.Core.Background;

namespace Dydus.Core.Logging;

/// <summary>A log file found in a logs folder.</summary>
/// <param name="Time">When the operation started (or the crash happened), from the file name.</param>
/// <param name="Result">From the file's header; null for a crash file or a header that can't be read.</param>
/// <param name="FromNotifier">In the background notifier's folder (the user's profile), not the app's.</param>
/// <param name="Finished">When the operation ended, to the second, from the file's header; null as for <paramref name="Result"/>.</param>
public sealed record LogFile(string Path, LogKind Kind, DateTimeOffset Time, LogResult? Result, bool FromNotifier, DateTimeOffset? Finished = null);

/// <summary>Log files in a logs folder: names, writing, pruning, listing and reading.</summary>
public static class LogFiles
{
    /// <summary>Only the newest operation logs are kept (crash files have their own limit, <see cref="CrashLog.Kept"/>).</summary>
    public const int Kept = 30;

    /// <summary>WHY a limit: the viewer shows the whole text, and a file in the user's profile is not necessarily ours.</summary>
    public const int MaxReadBytes = 2 * 1024 * 1024;

    internal const string ResultLabel = "Result: ";

    internal const string FinishedLabel = "Finished (UTC): ";

    internal const string InstallsLabel = "Installs: ";

    internal const string SummaryLabel = "Summary: ";

    internal const string HeaderTimeFormat = "yyyy-MM-dd HH:mm:ss";

    private const string Extension = ".txt";
    private const string TimeFormat = "yyyyMMdd-HHmmss-fff";

    /// <summary>WHY short: a check saves its log again on the UI thread.</summary>
    private const int MoveAttempts = 3;

    private static readonly TimeSpan _moveRetryDelay = TimeSpan.FromMilliseconds(10);

    /// <summary>The header only needs the first lines.</summary>
    private const int HeaderBytes = 1024;

    private static readonly LogKind[] _kinds = Enum.GetValues<LogKind>();

    /// <summary>The kind's word in file names and in the header, e.g. <c>gpu-check</c>.</summary>
    public static string Token(LogKind kind) => kind switch
    {
        LogKind.Check => "check",
        LogKind.GraphicsCheck => "gpu-check",
        LogKind.Update => "update",
        LogKind.GraphicsUpdate => "gpu-update",
        LogKind.Rollback => "rollback",
        LogKind.Cleanup => "cleanup",
        LogKind.Fix => "fix",
        LogKind.Crash => "crash",
        LogKind.OfflineDownload => "offline-download",
        LogKind.Backup => "backup",
        LogKind.GraphicsOptions => "gpu-options",
        LogKind.AppUpdate => "app-update",
        LogKind.AppInstall => "app-install",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static string Token(LogResult result) => result switch
    {
        LogResult.Succeeded => "succeeded",
        LogResult.Failed => "failed",
        LogResult.Partly => "partly",
        LogResult.Cancelled => "cancelled",
        LogResult.Unfinished => "unfinished",
        _ => throw new ArgumentOutOfRangeException(nameof(result)),
    };

    /// <summary><c>update-20261209-153000-123.txt</c>: UTC time, so names of one kind sort by age.</summary>
    public static string FileName(LogKind kind, DateTimeOffset utc) =>
        Token(kind) + "-" + utc.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture) + Extension;

    /// <summary>Reads a name <see cref="FileName"/> (or <see cref="CrashLog"/>) made; anything else is not a log file.</summary>
    public static bool TryParseName(string fileName, out LogKind kind, out DateTimeOffset utc)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        foreach (var candidate in _kinds)
        {
            string prefix = Token(candidate) + "-";
            if (fileName.StartsWith(prefix, StringComparison.Ordinal)
                && fileName.EndsWith(Extension, StringComparison.Ordinal)
                && fileName.Length == prefix.Length + TimeFormat.Length + Extension.Length
                && DateTime.TryParseExact(fileName.AsSpan(prefix.Length, TimeFormat.Length), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
            {
                kind = candidate;
                utc = new DateTimeOffset(time, TimeSpan.Zero);
                return true;
            }
        }

        kind = default;
        utc = default;
        return false;
    }

    /// <summary>
    /// Writes <paramref name="log"/> into the folder <paramref name="folder"/> returns: a new file the first time, the
    /// same file again after that (a check's log grows while its results are shown). Then deletes all but the newest
    /// <see cref="Kept"/> operation logs. Never throws: a log that can't be written must not stop what it logs.
    /// </summary>
    /// <param name="folder">Called inside the guard, so a folder that can't be opened is one more failure it swallows.</param>
    /// <param name="appStart">See <see cref="RunLog.Format"/>.</param>
    /// <returns>The file written, or null when it could not be.</returns>
    public static string? Write(Func<string> folder, RunLog log, LogResult result, string summary, DateTimeOffset nowUtc, string version, string windowsVersion, string? appStart = null)
    {
        string? written = TryWrite(folder, log, result, summary, nowUtc, version, windowsVersion, appStart);

        if (written is not null)
        {
            try
            {
                log.OnSaved();
            }
#pragma warning disable CA1031 // WHY every exception: callers save right after what they log (an install that already ran); a handler's bug must not undo that.
            catch (Exception)
#pragma warning restore CA1031
            {
                // WHY outside TryWrite's guard: the file is written, so the result stays its path, not "not saved".
            }
        }

        return written;
    }

    private static string? TryWrite(Func<string> folder, RunLog log, LogResult result, string summary, DateTimeOffset nowUtc, string version, string windowsVersion, string? appStart)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(folder);
            ArgumentNullException.ThrowIfNull(log);
            string text = log.Format(result, summary, nowUtc, version, windowsVersion, appStart);
            string directory = folder();
            Directory.CreateDirectory(directory);
            string path;
            if (log.Path is { } earlier)
            {
                Rewrite(earlier, text);
                path = earlier;
            }
            else
            {
                (path, var stream) = CreateNew(directory, log);
                WriteText(stream, text);
            }

            log.Path = path;
            Prune(directory, Kept);
            return path;
        }
#pragma warning disable CA1031 // A log must never break the operation it records.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary>
    /// Completes a log that an earlier start of the app saved as <see cref="LogResult.Unfinished"/>: one more line, and the
    /// header with how it ended. A log that has ended already stays as it is.
    /// </summary>
    /// <param name="ending">
    /// How it ended, from the version that was to be installed, with what to add below that line; null when it is not known (yet).
    /// </param>
    /// <returns>Whether the file was changed.</returns>
    /// <exception cref="IOException">The file can't be read or written.</exception>
    /// <exception cref="UnauthorizedAccessException">The same.</exception>
    public static bool Complete(string path, Func<AppVersion?, (LogResult Result, string Text, string? Details)?> ending, DateTimeOffset localNow)
    {
        ArgumentNullException.ThrowIfNull(ending);
        string text = Read(path);
        if (ParseResult(text) != LogResult.Unfinished || ending(AppVersion.Parse(HeaderValue(text, InstallsLabel))) is not var (result, said, details))
        {
            return false;
        }

        said = said.ReplaceLineEndings(" ");
        string[] lines = text.TrimEnd('\n').Split('\n');
        for (int i = 0; i < lines.Length && lines[i].Length > 0; i++)
        {
            lines[i] = lines[i].StartsWith(FinishedLabel, StringComparison.Ordinal) ? FinishedLabel + localNow.UtcDateTime.ToString(HeaderTimeFormat, CultureInfo.InvariantCulture)
                : lines[i].StartsWith(ResultLabel, StringComparison.Ordinal) ? ResultLabel + Token(result)
                : lines[i].StartsWith(SummaryLabel, StringComparison.Ordinal) ? SummaryLabel + said
                : lines[i];
        }

        Rewrite(path, string.Join('\n', lines) + "\n" + RunLog.Stamped(said, localNow) + "\n" + (details is null ? "" : "\n" + details.ReplaceLineEndings("\n") + "\n"));
        return true;
    }

    private static void WriteText(FileStream stream, string text)
    {
        using (stream)
        using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
        {
            writer.Write(text);
        }
    }

    /// <summary>
    /// Writes a saved log's file again. WHY a new file moved over the old one: the Logs tab may read the file while a
    /// check saves it again, and rewriting it in place would let that read see it empty or half written. Windows
    /// refuses the move while the file is open (the Logs tab holds it only for the moment of its read), so the move is
    /// tried again shortly; when it is still refused, the file is written in place.
    /// </summary>
    private static void Rewrite(string path, string text)
    {
        // WHY next to the file: a move within one folder replaces the file in one step, never copies it.
        string directory = System.IO.Path.GetDirectoryName(path)!;
        // WHY a random name, CreateNew and an extension the list ignores: nothing can be waiting under that name, and
        // a file left by a crash is never taken for a log.
        string temp = System.IO.Path.Combine(directory, System.IO.Path.GetRandomFileName() + ".tmp");
        try
        {
            WriteText(new FileStream(temp, FileMode.CreateNew, FileAccess.Write), text);
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.Move(temp, path, overwrite: true);
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < MoveAttempts)
                {
                    Thread.Sleep(_moveRetryDelay);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
        }

        WriteText(new FileStream(path, FileMode.Create, FileAccess.Write), text);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a leftover .tmp file, never listed as a log.
        }
    }

    /// <summary>
    /// A new file for a log's first save. WHY CreateNew and the next millisecond when taken: two logs of one kind
    /// started in the same millisecond (or a leftover file) must not overwrite each other, and a log must not stay
    /// unsaved because its name is taken.
    /// </summary>
    private static (string Path, FileStream Stream) CreateNew(string directory, RunLog log)
    {
        for (int i = 0; i < 10; i++)
        {
            string path = System.IO.Path.Combine(directory, FileName(log.Kind, log.Started.AddMilliseconds(i)));
            try
            {
                return (path, new FileStream(path, FileMode.CreateNew, FileAccess.Write));
            }
            catch (IOException) when (File.Exists(path))
            {
                // Taken: the next millisecond.
            }
        }

        throw new IOException("No free log file name.");
    }

    /// <summary>Deletes all but the newest <paramref name="keep"/> operation logs (not crash files) in <paramref name="directory"/>.</summary>
    public static void Prune(string directory, int keep)
    {
        var old = Directory.EnumerateFiles(directory, "*" + Extension)
            .Select(path => (path, ok: TryParseName(System.IO.Path.GetFileName(path), out var kind, out var time), kind, time))
            .Where(f => f.ok && f.kind != LogKind.Crash)
            .OrderBy(f => f.time)
            .SkipLast(keep);
        foreach (var (path, _, _, _) in old)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Kept for the next prune; one file too many is no harm.
            }
        }
    }

    /// <summary>The log and crash files in <paramref name="directory"/>, newest first. A missing folder has none.</summary>
    public static IReadOnlyList<LogFile> List(string directory, bool fromNotifier)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var files = new List<LogFile>();
        foreach (string path in Directory.EnumerateFiles(directory, "*" + Extension))
        {
            if (TryParseName(System.IO.Path.GetFileName(path), out var kind, out var time))
            {
                string header = kind == LogKind.Crash ? "" : ReadHeader(path);
                files.Add(new LogFile(path, kind, time, ParseResult(header), fromNotifier, ParseFinished(header)));
            }
        }

        return [.. files.OrderByDescending(f => f.Time)];
    }

    /// <summary>
    /// The log of the run that wrote a history entry at <paramref name="time"/>: the entry was written while that run was
    /// going on. Null when there is none (an old log that was deleted, a run in the CLI).
    /// </summary>
    public static LogFile? OfRun(IEnumerable<LogFile> logs, DateTimeOffset time)
    {
        ArgumentNullException.ThrowIfNull(logs);

        // WHY a second more: the header has the end without its fraction.
        return logs
            .Where(l => l.Kind is LogKind.Update or LogKind.GraphicsUpdate or LogKind.GraphicsOptions or LogKind.Rollback
                && l.Time <= time
                && l.Finished is { } finished && time < finished.AddSeconds(1))
            .MaxBy(l => l.Time);
    }

    /// <summary>The first lines of a log, or nothing when the file can't be read.</summary>
    private static string ReadHeader(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] buffer = new byte[HeaderBytes];
            int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            return Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>The <c>Result:</c> line of a header.</summary>
    public static LogResult? ParseResult(string header)
    {
        string? token = HeaderValue(header, ResultLabel);
        return token is null ? null : Enum.GetValues<LogResult>().Where(r => Token(r) == token).Select(r => (LogResult?)r).FirstOrDefault();
    }

    /// <summary>The <c>Finished (UTC):</c> line of a header.</summary>
    public static DateTimeOffset? ParseFinished(string header) =>
        DateTimeOffset.TryParseExact(HeaderValue(header, FinishedLabel), HeaderTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : null;

    private static string? HeaderValue(string header, string label)
    {
        ArgumentNullException.ThrowIfNull(header);

        // The header ends at the first empty line; the lines below are the log's own.
        return header.Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .TakeWhile(l => l.Length > 0)
            .FirstOrDefault(l => l.StartsWith(label, StringComparison.Ordinal))?[label.Length..];
    }

    /// <summary>A file's text, at most <see cref="MaxReadBytes"/> of it (then with a note that it was cut).</summary>
    /// <exception cref="IOException">The file can't be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file can't be opened.</exception>
    public static string Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] buffer = new byte[MaxReadBytes + 1];
        int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        int length = Math.Min(read, MaxReadBytes);
        if (read > MaxReadBytes)
        {
            // WHY: the cut must not split a character; a byte 10xxxxxx right after it continues the character before.
            while (length > 0 && (buffer[length] & 0xC0) == 0x80)
            {
                length--;
            }
        }

        string text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetString(buffer, 0, length);
        return read > MaxReadBytes
            ? text + string.Create(CultureInfo.InvariantCulture, $"\n\n(The file is larger than {MaxReadBytes / 1024 / 1024} MB; only its beginning is shown.)\n")
            : text;
    }
}
