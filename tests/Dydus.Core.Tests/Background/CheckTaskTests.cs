using System.Xml.Linq;
using Dydus.Core.Background;

namespace Dydus.Core.Tests.Background;

public class CheckTaskTests
{
    private static readonly XNamespace _ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private const string Notifier = @"C:\Program Files\DYDUŚ & Co\dydus-notifier.exe";
    private const string Sid = "S-1-5-21-1-2-3-1001";

    // Wednesday 30 December 2026, 14:05:31.
    private static readonly DateTime _start = new(2026, 12, 30, 14, 5, 31);

    private static XElement Build(CheckFrequency frequency, DateTime? start = null) =>
        XElement.Parse(CheckTask.BuildXml(Notifier, Sid, frequency, start ?? _start));

    private static string Value(XElement task, params string[] path)
    {
        var element = task;
        foreach (string name in path)
        {
            element = element.Element(_ns + name) ?? throw new Xunit.Sdk.XunitException($"No <{name}> in {element.Name.LocalName}");
        }

        return element.Value;
    }

    [Fact]
    public void RunsAsTheUser_NotElevated_OnlyWhenLoggedOn()
    {
        var task = Build(CheckFrequency.Weekly);

        Assert.Equal(Sid, Value(task, "Principals", "Principal", "UserId"));
        Assert.Equal("InteractiveToken", Value(task, "Principals", "Principal", "LogonType"));
        Assert.Equal("LeastPrivilege", Value(task, "Principals", "Principal", "RunLevel"));
    }

    [Fact]
    public void RunsTheNotifierWithTheFixedArgument_PathEscaped()
    {
        string xml = CheckTask.BuildXml(Notifier, Sid, CheckFrequency.Daily, _start);
        var task = XElement.Parse(xml);

        Assert.Equal(Notifier, Value(task, "Actions", "Exec", "Command"));
        Assert.Equal("--check", Value(task, "Actions", "Exec", "Arguments"));
        Assert.Contains("&amp; Co", xml, StringComparison.Ordinal);
    }

    [Fact]
    public void Settings_MissedRunsCatchUp_NeedsNetwork_RunsOnBattery_OneHourLimit()
    {
        var task = Build(CheckFrequency.Monthly);

        Assert.Equal("true", Value(task, "Settings", "StartWhenAvailable"));
        Assert.Equal("true", Value(task, "Settings", "RunOnlyIfNetworkAvailable"));
        Assert.Equal("false", Value(task, "Settings", "DisallowStartIfOnBatteries"));
        Assert.Equal("false", Value(task, "Settings", "StopIfGoingOnBatteries"));
        Assert.Equal("IgnoreNew", Value(task, "Settings", "MultipleInstancesPolicy"));
        Assert.Equal("PT1H", Value(task, "Settings", "ExecutionTimeLimit"));
        Assert.Equal("false", Value(task, "Settings", "Hidden"));
    }

    [Fact]
    public void Daily_StartsTomorrowAtTheSameMinute()
    {
        var task = Build(CheckFrequency.Daily);

        Assert.Equal("2026-12-31T14:05:00", Value(task, "Triggers", "CalendarTrigger", "StartBoundary"));
        Assert.Equal("1", Value(task, "Triggers", "CalendarTrigger", "ScheduleByDay", "DaysInterval"));
    }

    [Fact]
    public void Weekly_OnTheSameWeekday()
    {
        var week = Build(CheckFrequency.Weekly).Element(_ns + "Triggers")!.Element(_ns + "CalendarTrigger")!.Element(_ns + "ScheduleByWeek")!;

        Assert.Equal("1", week.Element(_ns + "WeeksInterval")!.Value);
        Assert.Equal(["Wednesday"], week.Element(_ns + "DaysOfWeek")!.Elements().Select(e => e.Name.LocalName));
    }

    [Theory]
    [InlineData(5, "5")]
    [InlineData(28, "28")]
    [InlineData(30, "28")]
    [InlineData(31, "28")]
    public void Monthly_OnTheSameDay_AtMostThe28th_EveryMonth(int day, string expected)
    {
        var month = Build(CheckFrequency.Monthly, new DateTime(2026, 12, day, 9, 0, 0))
            .Element(_ns + "Triggers")!.Element(_ns + "CalendarTrigger")!.Element(_ns + "ScheduleByMonth")!;

        Assert.Equal(expected, Value(month, "DaysOfMonth", "Day"));
        Assert.Equal(12, month.Element(_ns + "Months")!.Elements().Count());
    }

    [Fact]
    public void RelativeNotifierPath_Throws() =>
        Assert.Throws<ArgumentException>(() => CheckTask.BuildXml("dydus-notifier.exe", Sid, CheckFrequency.Daily, _start));

    [Fact]
    public void UnknownFrequency_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => CheckTask.BuildXml(Notifier, Sid, (CheckFrequency)7, _start));
}
