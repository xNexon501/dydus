using System.Text.RegularExpressions;

namespace Dydus.Core.Logging;

/// <summary>
/// What the installer wrote about an update or install of DYDUŚ that did not go in, made short enough for a bug report. Its own
/// log has several lines for each of a few hundred files.
/// </summary>
public static partial class SetupLog
{
    /// <summary>How often a kind of line is kept. WHY not a list of the routine lines: Inno Setup's texts "are subject to change without notice".</summary>
    private const int KeptOfAKind = 3;

    /// <summary>The last lines are always kept: they say how it ended.</summary>
    private const int LastLines = 40;

    private const int MaxLines = 300;

    /// <summary>The lines worth reading, in their order, with "..." where some were left out. Empty for an empty log.</summary>
    public static string Shorten(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // WHY: Setup unpacks itself into the user's temporary folder, and this text is made to be posted.
        string[] lines = WithoutUserFolder(text.ReplaceLineEndings("\n").Trim('\n', '\uFEFF')).Split('\n');
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var kept = new List<string>();
        bool gap = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string kind = KindOf(lines[i]);
            int count = seen[kind] = seen.GetValueOrDefault(kind) + 1;
            bool last = i >= lines.Length - LastLines;
            if (lines[i].Length == 0 || (!last && (count > KeptOfAKind || kept.Count >= MaxLines - LastLines)))
            {
                gap = true;
                continue;
            }

            if (gap)
            {
                kept.Add("...");
                gap = false;
            }

            kept.Add(lines[i].TrimEnd());
        }

        return string.Join('\n', kept);
    }

    /// <summary>The text with every user's own folder as <c>%USERPROFILE%</c>: its name is often the user's.</summary>
    internal static string WithoutUserFolder(string text) => UserFolder().Replace(text, "%USERPROFILE%");

    /// <summary>What a line says without its time and without what it says it about: "Dest filename", "Installing the file.".</summary>
    private static string KindOf(string line)
    {
        string said = Time().Replace(line, "");
        int colon = said.IndexOf(": ", StringComparison.Ordinal);
        return Digits().Replace(colon > 0 ? said[..colon] : said, "0");
    }

    [GeneratedRegex(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+\s*", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Time();

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Digits();

    [GeneratedRegex(@"[A-Z]:\\Users\\(?!Public\\)[^\\""\n]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 5000)]
    private static partial Regex UserFolder();
}
