using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Dydus.Core.Background;

/// <summary>
/// The Task Scheduler task that opens DYDUŚ once after a restart the user clicked in it. The app deletes it as soon as it
/// starts; the end boundary removes it when the app never does.
/// </summary>
public static class RestartTask
{
    public const string Name = "Open after restart";

    /// <summary>
    /// How long after the restart was clicked a logon still opens the app. WHY not longer: when the user says no to the
    /// administrator question, the task stays and would ask again at every logon until then.
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);

    /// <summary>WHY a delay: at the moment of the logon the desktop is not there yet, and it is what opens the app.</summary>
    private const string Delay = "PT5S";

    private static readonly XNamespace _ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>The definition: at the logon of <paramref name="userSid"/>, <paramref name="explorerPath"/> opens the app.</summary>
    /// <remarks>
    /// WHY through Explorer and without elevation: Windows then asks for administrator rights as at any other start. A task
    /// that starts the app elevated would skip that question for whatever sits in the exe's place (the portable app is often
    /// in a folder the user can write) or in the user's environment variables, which .NET loads code from.
    /// </remarks>
    public static string BuildXml(string explorerPath, string appPath, string userSid, DateTimeOffset now)
    {
        // WHY WindowsPath: see CheckTask. A path with a quote is not possible on Windows, so quoting it is safe.
        if (!WindowsPath.IsFullyQualified(explorerPath) || !WindowsPath.IsFullyQualified(appPath) || appPath.Contains('"', StringComparison.Ordinal))
        {
            throw new ArgumentException($"Not a full path: {explorerPath}, {appPath}");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        var task = new XElement(
            _ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(
                _ns + "RegistrationInfo",
                new XElement(_ns + "Author", ProductInfo.Name),
                new XElement(_ns + "Description", $"Opens {ProductInfo.Name} once after the restart that finishes a driver update, then it is deleted."),
                new XElement(_ns + "URI", $@"\{CheckTask.Folder}\{Name}")),
            new XElement(
                _ns + "Triggers",
                new XElement(
                    _ns + "LogonTrigger",
                    new XElement(_ns + "EndBoundary", (now + Lifetime).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)),
                    new XElement(_ns + "Enabled", "true"),
                    new XElement(_ns + "UserId", userSid),
                    new XElement(_ns + "Delay", Delay))),
            new XElement(
                _ns + "Principals",
                new XElement(
                    _ns + "Principal",
                    new XAttribute("id", "Author"),
                    new XElement(_ns + "UserId", userSid),
                    new XElement(_ns + "LogonType", "InteractiveToken"),
                    new XElement(_ns + "RunLevel", "LeastPrivilege"))),
            new XElement(
                _ns + "Settings",
                new XElement(_ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(_ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(_ns + "StopIfGoingOnBatteries", "false"),
                new XElement(_ns + "Enabled", "true"),
                new XElement(_ns + "Hidden", "false"),
                new XElement(_ns + "ExecutionTimeLimit", "PT5M"),
                new XElement(_ns + "DeleteExpiredTaskAfter", "PT0S"),
                // Normal priority; the default is below it.
                new XElement(_ns + "Priority", "5")),
            new XElement(
                _ns + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(
                    _ns + "Exec",
                    new XElement(_ns + "Command", explorerPath),
                    new XElement(_ns + "Arguments", $"\"{appPath}\""))));

        using var text = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(text, new XmlWriterSettings { Indent = true, NewLineChars = "\n" }))
        {
            new XDocument(task).Save(writer);
        }

        return text.ToString();
    }
}
