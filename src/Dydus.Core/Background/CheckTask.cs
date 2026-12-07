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

/// <summary>What a task in DYDUŚ's place in Task Scheduler runs and for whom.</summary>
/// <param name="Command">The program it runs.</param>
/// <param name="Argument">Its arguments.</param>
/// <param name="UserId">The account it runs as, as Task Scheduler stores it (DYDUŚ writes a SID), or null.</param>
/// <param name="Frequency">How often it runs, for a check task this version defines; otherwise null.</param>
public sealed record CheckTaskDefinition(string Command, string Argument, string? UserId, CheckFrequency? Frequency)
{
    /// <summary>The task DYDUŚ registers for a moment while the check is turned off (<see cref="CheckTask.BuildUnregisterXml"/>).</summary>
    public bool IsUnregister => Argument == CheckTask.UnregisterArgument;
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
    /// The notifier's only argument in the task <see cref="BuildUnregisterXml"/> defines: remove the notification
    /// registration it left in the user's registry.
    /// </summary>
    public const string UnregisterArgument = "--unregister";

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
        if (!Enum.IsDefined(frequency))
        {
            throw new ArgumentOutOfRangeException(nameof(frequency));
        }

        start = new DateTime(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0, DateTimeKind.Unspecified);
        return Build(
            notifierPath,
            userSid,
            Argument,
            $"Checks for driver updates and a new {ProductInfo.Name} version, and shows a notification when there are any. Never installs anything.",
            Trigger(frequency, start),
            needsNetwork: true);
    }

    /// <summary>
    /// The definition the task gets for a moment while the check is turned off: no trigger, runs the notifier once with
    /// <see cref="UnregisterArgument"/> when started. WHY through the task: the registration is in the user's registry
    /// and only the notifier, running as the user without admin rights, may remove it; the elevated app can't start a
    /// non-elevated process on its own.
    /// </summary>
    public static string BuildUnregisterXml(string notifierPath, string userSid) =>
        Build(
            notifierPath,
            userSid,
            UnregisterArgument,
            $"Removes the notification registration of {ProductInfo.Name}'s background check. Deleted right after it ran.",
            trigger: null,
            needsNetwork: false);

    /// <summary>
    /// How often the task in <paramref name="xml"/> (as Task Scheduler returns it) runs, or null when it is not a
    /// background check task this version defines: another argument, another action, or a trigger it never writes.
    /// </summary>
    public static CheckFrequency? ReadFrequency(string xml) => Describe(xml)?.Frequency;

    /// <summary>
    /// What the task in <paramref name="xml"/> runs and for whom, or null when it is not XML with a single program to
    /// run. <see cref="CheckTaskDefinition.Frequency"/> is set only for a check task this version defines.
    /// </summary>
    public static CheckTaskDefinition? Describe(string xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        XElement task;
        try
        {
            // WHY a reader of our own: no DTD (the XML comes from outside the process) and a size limit.
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 };
            using var reader = XmlReader.Create(new StringReader(xml), settings);
            task = XElement.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }

        var exec = task.Elements(_ns + "Actions").Elements(_ns + "Exec").ToList();
        if (exec.Count != 1)
        {
            return null;
        }

        string command = exec[0].Element(_ns + "Command")?.Value ?? "";
        string argument = exec[0].Element(_ns + "Arguments")?.Value ?? "";
        string? userId = task.Elements(_ns + "Principals").Elements(_ns + "Principal").Elements(_ns + "UserId").FirstOrDefault()?.Value;
        return new CheckTaskDefinition(command, argument, userId, argument == Argument ? Frequency(task) : null);
    }

    private static CheckFrequency? Frequency(XElement task)
    {
        var triggers = task.Elements(_ns + "Triggers").Elements().ToList();
        if (triggers.Count != 1 || triggers[0].Name != _ns + "CalendarTrigger")
        {
            return null;
        }

        var calendar = triggers[0];
        if (calendar.Element(_ns + "ScheduleByDay") is not null)
        {
            return CheckFrequency.Daily;
        }

        if (calendar.Element(_ns + "ScheduleByWeek") is not null)
        {
            return CheckFrequency.Weekly;
        }

        return calendar.Element(_ns + "ScheduleByMonth") is not null ? CheckFrequency.Monthly : null;
    }

    private static string Build(string notifierPath, string userSid, string argument, string description, XElement? trigger, bool needsNetwork)
    {
        // WHY WindowsPath: the task always runs on Windows, and Path's rules on Linux would refuse C:\ in tests there.
        if (!WindowsPath.IsFullyQualified(notifierPath))
        {
            throw new ArgumentException($"Not a full path: {notifierPath}", nameof(notifierPath));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        var task = new XElement(
            _ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(
                _ns + "RegistrationInfo",
                new XElement(_ns + "Author", ProductInfo.Name),
                new XElement(_ns + "Description", description),
                new XElement(_ns + "URI", $@"\{Folder}\{Name}")),
            // No Triggers element at all for a task that only runs when started (the schema allows leaving it out).
            trigger is null ? null : new XElement(_ns + "Triggers", trigger),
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
                new XElement(_ns + "RunOnlyIfNetworkAvailable", needsNetwork ? "true" : "false"),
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
                    new XElement(_ns + "Arguments", argument))));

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
