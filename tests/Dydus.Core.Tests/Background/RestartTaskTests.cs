using System.Xml.Linq;
using Dydus.Core.Background;

namespace Dydus.Core.Tests.Background;

/// <summary>Task Scheduler reads this XML as it is, so what keeps the task harmless is pinned here.</summary>
public class RestartTaskTests
{
    private const string Explorer = @"C:\Windows\explorer.exe";
    private const string Sid = "S-1-5-21-1-2-3-1001";
    private static readonly XNamespace _ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static XElement Task(string app = @"C:\Program Files\DYDUŚ & Co\Dydus.exe") =>
        XElement.Parse(RestartTask.BuildXml(Explorer, app, Sid, new DateTimeOffset(2026, 12, 22, 23, 30, 0, TimeSpan.FromHours(1))));

    private static string? Value(XElement task, params string[] path) =>
        path.Aggregate((XElement?)task, (e, name) => e?.Element(_ns + name))?.Value;

    /// <summary>With admin rights and no question, whoever swaps the exe or sets a variable for .NET would get them too.</summary>
    [Fact]
    public void NeverElevated_WindowsAsksAsUsual()
    {
        var task = Task();

        Assert.Equal("LeastPrivilege", Value(task, "Principals", "Principal", "RunLevel"));
        Assert.Equal("InteractiveToken", Value(task, "Principals", "Principal", "LogonType"));
        Assert.Equal(Explorer, Value(task, "Actions", "Exec", "Command"));
        Assert.Equal(@"""C:\Program Files\DYDUŚ & Co\Dydus.exe""", Value(task, "Actions", "Exec", "Arguments"));
    }

    [Fact]
    public void OnlyThisUsersLogon_AndOnlyForTwoHours()
    {
        var task = Task();

        Assert.Equal(Sid, Value(task, "Triggers", "LogonTrigger", "UserId"));
        Assert.Equal("2026-12-23T00:30:00Z", Value(task, "Triggers", "LogonTrigger", "EndBoundary"));
        Assert.Equal("PT0S", Value(task, "Settings", "DeleteExpiredTaskAfter"));
        Assert.Single(task.Elements(_ns + "Triggers").Elements());
    }

    [Fact]
    public void ALaptopOnBatteryStartsItToo() => Assert.Equal("false", Value(Task(), "Settings", "DisallowStartIfOnBatteries"));

    [Theory]
    [InlineData("Dydus.exe")]
    [InlineData("C:\\a\" \"b\\Dydus.exe")]
    public void OnlyAFullPath(string app) => Assert.Throws<ArgumentException>(() => Task(app));
}
