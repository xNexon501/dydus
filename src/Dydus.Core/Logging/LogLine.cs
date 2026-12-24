namespace Dydus.Core.Logging;

/// <summary>How a line of a log is shown.</summary>
public enum LogTone
{
    Normal,

    /// <summary>An address that was asked: there are hundreds of them, and only a bug report needs them.</summary>
    Quiet,

    /// <summary>An update that was found.</summary>
    Found,

    /// <summary>Something did not work.</summary>
    Problem,
}

/// <summary>
/// One line of a log, taken apart for showing it: the time stands in a column of its own, and what is less or more
/// important gets another colour. The text itself is never changed, so that what is copied is what is in the file.
/// </summary>
/// <param name="Time">e.g. <c>02:31:25</c>; null for a line without one (the header, the rest of a longer text).</param>
/// <param name="Text">The line without its time.</param>
/// <param name="Tone">How it is shown.</param>
public sealed record LogLine(string? Time, string Text, LogTone Tone)
{
    /// <summary>What <see cref="RunLog"/> writes between the time and the text.</summary>
    private const string Gap = "  ";

    private const int TimeLength = 8;

    public static LogLine Parse(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        bool stamped = line.Length >= TimeLength + Gap.Length
            && TimeOnly.TryParseExact(line.AsSpan(0, TimeLength), "HH:mm:ss", out _)
            && line.AsSpan(TimeLength).StartsWith(Gap, StringComparison.Ordinal);
        string text = stamped ? line[(TimeLength + Gap.Length)..] : line;
        return new LogLine(stamped ? line[..TimeLength] : null, text, ToneOf(text));
    }

    private static LogTone ToneOf(string text)
    {
        // A run numbers its lines by driver: "[2] Warning: ...", "[2/4] Installing ...".
        if (text.StartsWith('[') && text.IndexOf("] ", StringComparison.Ordinal) is > 0 and var end)
        {
            text = text[(end + 2)..];
        }

        return text.StartsWith("GET ", StringComparison.Ordinal) ? LogTone.Quiet
            : text.StartsWith("Update: ", StringComparison.Ordinal) ? LogTone.Found
            : text.StartsWith("Failed: ", StringComparison.Ordinal)
                || text.StartsWith("Warning: ", StringComparison.Ordinal)
                || text.Contains(" failed: ", StringComparison.Ordinal)
                || text.Contains(" FAILED", StringComparison.Ordinal) ? LogTone.Problem
            : LogTone.Normal;
    }
}
