using System.Text.RegularExpressions;
using Dydus.Core.Hardware;

namespace Dydus.Core.Logging;

/// <summary>
/// The part of Windows' own device install log (<c>setupapi.dev.log</c>) that says why a driver did not go in, made short enough
/// for a bug report. WHY: the call that installs a driver answers with one number, while the log names the driver Windows ranked
/// higher, the file that is missing or the signature it refused.
/// <para>
/// Format (Microsoft Learn, "Format of a Text Log Section"): a section for each install, from <c>&gt;&gt;&gt;  [title]</c> to
/// <c>&lt;&lt;&lt;  [Exit status: ...]</c>, always in English. A warning starts with <c>!</c>, an error with <c>!!!</c>.
/// </para>
/// </summary>
public static partial class WindowsInstallLog
{
    /// <summary>The title, the start time and what was asked for.</summary>
    private const int FirstLines = 6;

    /// <summary>How the section ended, and usually why.</summary>
    private const int LastLines = 30;

    /// <summary>WHY the newest ones: a maker's setup can install dozens of parts, and what stopped it comes last.</summary>
    private const int MaxSections = 4;

    /// <summary>
    /// The sections of <paramref name="text"/> that failed; when none did, the installs with a warning (Windows can report success
    /// and keep the old driver). Empty when there are neither. Without the parts that name this PC or its user.
    /// </summary>
    public static string Pick(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sections = Sections(text);
        var picked = sections.Where(Failed).ToList();
        if (picked.Count == 0)
        {
            picked = [.. sections.Where(s => s[0].Contains("[Device Install", StringComparison.Ordinal) && s.Any(l => l.StartsWith('!')))];
        }

        return string.Join("\n\n", picked.TakeLast(MaxSections).Select(s => WithoutPersonalData(string.Join('\n', Shorten(s)))));
    }

    /// <summary>WHY a section without its last line counts too: Windows or the setup may have stopped in the middle.</summary>
    private static bool Failed(List<string> section) =>
        section.Any(l => l.StartsWith("!!!", StringComparison.Ordinal))
        || !section[^1].StartsWith("<<<  [Exit status: SUCCESS", StringComparison.Ordinal);

    private static List<List<string>> Sections(string text)
    {
        var sections = new List<List<string>>();
        List<string>? open = null;
        foreach (string line in text.ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd()))
        {
            if (line.StartsWith(">>>  [", StringComparison.Ordinal))
            {
                open = [];
                sections.Add(open);
            }

            // The command line is DYDUŚ's own, with the folder the user keeps it in.
            if (open is null || line.Length == 0 || line.TrimStart().StartsWith("cmd:", StringComparison.Ordinal))
            {
                continue;
            }

            open.Add(line);
            if (line.StartsWith("<<<  [", StringComparison.Ordinal))
            {
                open = null;
            }
        }

        return sections;
    }

    private static IEnumerable<string> Shorten(List<string> section)
    {
        bool gap = false;
        for (int i = 0; i < section.Count; i++)
        {
            if (i >= FirstLines && i < section.Count - LastLines && !section[i].StartsWith('!'))
            {
                gap = true;
                continue;
            }

            if (gap)
            {
                yield return "...";
                gap = false;
            }

            yield return section[i];
        }
    }

    /// <summary>
    /// WHY: a user posts this text. The last part of a device's instance ID holds serial numbers and Bluetooth addresses; the
    /// parts before it say which device it is.
    /// </summary>
    private static string WithoutPersonalData(string text) =>
        DumpAnonymizer.ScrubMacAddresses(InstanceId().Replace(SetupLog.WithoutUserFolder(text), @"${device}\..."));

    /// <summary>
    /// <c>ENUMERATOR\device\instance</c>, the enumerator in capitals as Windows writes it. Not a file: that has a drive or a
    /// backslash in front, or starts with <c>System32</c>.
    /// </summary>
    [GeneratedRegex(@"(?<![\w\\:.%])(?<device>(?!SYSTEM32\\|SYSTEMROOT\\)[A-Z][A-Z0-9_]+\\[^\\\s'""\]]+)\\[^\\\s'""\]]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 5000)]
    private static partial Regex InstanceId();
}
