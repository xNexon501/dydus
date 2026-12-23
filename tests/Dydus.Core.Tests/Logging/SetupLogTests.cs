using System.Globalization;
using System.Text;
using Dydus.Core.Logging;

namespace Dydus.Core.Tests.Logging;

public class SetupLogTests
{
    [Fact]
    public void AShortLog_StaysAsItIs_WithoutTheUsersName()
    {
        string text = "2026-12-23 14:39:14.123   Log opened. (Time zone: UTC+01:00)\r\n2026-12-23 14:39:14.130   Setup command line: \"C:\\Users\\Jan Nowak\\AppData\\Local\\Temp\\is-A.tmp\\x.tmp\" /VERYSILENT\r\n";

        Assert.Equal(
            "2026-12-23 14:39:14.123   Log opened. (Time zone: UTC+01:00)\n2026-12-23 14:39:14.130   Setup command line: \"%USERPROFILE%\\AppData\\Local\\Temp\\is-A.tmp\\x.tmp\" /VERYSILENT",
            SetupLog.Shorten(text));
    }

    [Fact]
    public void ThePublicDesktop_IsNobodysName() =>
        Assert.Equal(@"Dest filename: C:\Users\Public\Desktop\x.lnk", SetupLog.Shorten(@"Dest filename: C:\Users\Public\Desktop\x.lnk"));

    [Fact]
    public void AnEmptyLog_IsEmpty() => Assert.Equal("", SetupLog.Shorten("\r\n"));

    /// <summary>The error is far from the end: Setup takes every copied file back after it.</summary>
    [Fact]
    public void AnErrorBetweenHundredsOfRoutineLines_IsKept()
    {
        var text = new StringBuilder("2026-12-23 14:39:14.000   Log opened.\n");
        void Line(string said) => text.Append(CultureInfo.InvariantCulture, $"2026-12-23 14:39:15.000   {said}\n");
        for (int i = 0; i < 270; i++)
        {
            Line("-- File entry --");
            Line($"Dest filename: C:\\Program Files\\Dydus\\file{i}.dll");
            Line("Installing the file.");
        }

        Line("Message box (Abort/Retry/Ignore):");
        text.Append("C:\\Program Files\\Dydus\\Dydus.exe\n\nDeleteFile failed; code 5.\n");
        for (int i = 0; i < 270; i++)
        {
            Line($"Deleting file: C:\\Program Files\\Dydus\\file{i}.dll");
        }

        Line("Log closed.");

        string[] lines = SetupLog.Shorten(text.ToString()).Split('\n');

        Assert.InRange(lines.Length, 45, 70);
        Assert.Contains("DeleteFile failed; code 5.", lines);
        Assert.Contains("C:\\Program Files\\Dydus\\Dydus.exe", lines);
        Assert.Contains("...", lines);
        Assert.EndsWith("Log closed.", lines[^1], StringComparison.Ordinal);
        Assert.Equal(3, lines.Count(l => l.Contains("Dest filename", StringComparison.Ordinal)));
    }

    [Fact]
    public void ALogOfOnlyDifferentLines_IsCutInTheMiddle()
    {
        string text = string.Join('\n', Enumerable.Range(0, 900).Select(i => new string((char)('a' + (i % 26)), 1 + (i / 26))));

        string[] lines = SetupLog.Shorten(text).Split('\n');

        Assert.Equal(301, lines.Length);
        Assert.Equal(text.Split('\n')[^1], lines[^1]);
    }
}
