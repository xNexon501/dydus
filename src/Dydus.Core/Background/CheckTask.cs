using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Dydus.Core.Background;

/// <summary>How often the background check runs.</summary>
public enum CheckFrequency
{
    Daily,

    /// <summary>Once a week, on the weekday the check was turned on.</summary>
    Weekly,

    /// <summary>Once a month, on the day of the month the check was turned on (at most the 28th).</summary>
    Monthly,
}

/// <summary>
/// The Task Scheduler task that runs the background check: where it lives and its XML definition
/// (Task Scheduler schema, <c>http://schemas.microsoft.com/windows/2004/02/mit/task</c>).
/// </summary>
public static class CheckTask
{
    /// <summary>Task Scheduler folder under the root folder (ASCII: it is a name other tools show and type).</summary>
    public const string Folder = ProductInfo.AsciiName;

    public const string Name = "Check for updates";

    /// <summary>The notifier's only argument when the task starts it. Fixed: nothing is ever added to it.</summary>
    public const string Argument = "--check";

    /// <summary>
    /// WHY the 28th at most: a monthly trigger on the 29th-31st would skip the months that don't have that day.
    /// </summary>
    public const int LastMonthlyDay = 28;

    private static readonly XNamespace _ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static readonly string[] _months =
        ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    /// <summary>
    /// The task definition.
    /// </summary>
    /// <param name="notifierPath">Full path of the notifier exe.</param>
    /// <param name="userSid">SID of the user the task runs as (the logged-on user who turned it on).</param>
    /// <param name="frequency">How often it runs.</param>
    /// <param name="start">
    /// Local time it was turned on: the first run is at this time of day, on this weekday (weekly) or day of the month
    /// (monthly), from the next period on.
    /// </param>
    public static string BuildXml(string notifierPath, string userSid, CheckFrequency frequency, DateTime start)
    {
        // WHY WindowsPath: the task always runs on Windows, and Path's rules on Linux would refuse C:\ in tests there.
        if (!WindowsPath.IsFullyQualified(notifierPath))
        {
            throw new ArgumentException($"Not a full path: {notifierPath}", nameof(notifierPath));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        if (!Enum.IsDefined(frequency))
        {
            throw new ArgumentOutOfRangeException(nameof(frequency));
        }

        start = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0, DateTimeKind.Unspecified);
        var task = new XElement(
            _ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(
                _ns + "RegistrationInfo",
                new XElement(_ns + "Author", ProductInfo.Name),
                new XElement(
                    _ns + "Description",
                    $"Checks for driver updates and a new {ProductInfo.Name} version, and shows a notification when there are any. Never installs anything."),
                new XElement(_ns + "URI", $@"\{Folder}\{Name}")),
            new XElement(_ns + "Triggers", Trigger(frequency, start)),
            new XElement(
                _ns + "Principals",
                new XElement(
                    _ns + "Principal",
                    new XAttribute("id", "Author"),
                    new XElement(_ns + "UserId", userSid),
                    // WHY: runs only while that user is logged on, with the user's own non-elevated token, so the
                    // check (and the notification, which an elevated process can't show) never has admin rights.
                    new XElement(_ns + "LogonType", "InteractiveToken"),
                    new XElement(_ns + "RunLevel", "LeastPrivilege"))),
            new XElement(
                _ns + "Settings",
                new XElement(_ns + "MultipleInstancesPolicy", "IgnoreNew"),
                // WHY also on battery: laptops spend much of their time on it, and the check is light (no download).
                new XElement(_ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(_ns + "StopIfGoingOnBatteries", "false"),
                new XElement(_ns + "AllowHardTerminate", "true"),
                // A run missed while the PC was off happens as soon as it can.
                new XElement(_ns + "StartWhenAvailable", "true"),
                new XElement(_ns + "RunOnlyIfNetworkAvailable", "true"),
                new XElement(_ns + "AllowStartOnDemand", "true"),
                new XElement(_ns + "Enabled", "true"),
                // WHY visible: the user can see what DYDUŚ scheduled in Task Scheduler.
                new XElement(_ns + "Hidden", "false"),
                new XElement(_ns + "ExecutionTimeLimit", "PT1H")),
            new XElement(
                _ns + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(
                    _ns + "Exec",
                    new XElement(_ns + "Command", notifierPath),
                    new XElement(_ns + "Arguments", Argument))));

        var settings = new XmlWriterSettings { Indent = true, NewLineChars = "\n", OmitXmlDeclaration = false };
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(text, settings))
        {
            new XDocument(task).Save(writer);
        }

        return text.ToString();
    }

    private static XElement Trigger(CheckFrequency frequency, DateTime start)
    {
        object schedule = frequency switch
        {
            CheckFrequency.Daily => new XElement(_ns + "ScheduleByDay", new XElement(_ns + "DaysInterval", 1)),
            CheckFrequency.Weekly => new XElement(
                _ns + "ScheduleByWeek",
                new XElement(_ns + "WeeksInterval", 1),
                new XElement(_ns + "DaysOfWeek", new XElement(_ns + start.DayOfWeek.ToString()))),
            _ => new XElement(
                _ns + "ScheduleByMonth",
                new XElement(_ns + "DaysOfMonth", new XElement(_ns + "Day", Math.Min(start.Day, LastMonthlyDay))),
                new XElement(_ns + "Months", _months.Select(m => new XElement(_ns + m)))),
        };

        // WHY from tomorrow: the user just turned it on (and usually just checked in the app). The trigger then fires
        // on the next matching day. StartBoundary without an offset is local time, so the run keeps its hour across
        // DST changes.
        var first = start.AddDays(1);

        // Element order matters here: the trigger base type is a sequence (StartBoundary, ...), then the schedule.
        return new XElement(
            _ns + "CalendarTrigger",
            new XElement(_ns + "StartBoundary", first.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)),
            schedule);
    }
}
