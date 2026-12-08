using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Dydus.Core.DriverPackages;

/// <summary>
/// The Task Scheduler task that runs a vendor's signed unpacker once as LocalSystem (AMD's chipset package). WHY
/// LocalSystem and not the elevated app's own account: AMD's launcher copies its MSI into the running account's
/// <c>%APPDATA%</c> (it ignores a changed APPDATA and TEMP) and then has msiexec read it with full rights. In the
/// logged-on user's profile any program of that user could swap the MSI in between; LocalSystem's profile is writable
/// only by SYSTEM and administrators. WHY a task: it is the documented way for an administrator to start a program as
/// LocalSystem without installing a service. The task has no trigger, runs when DYDUŚ starts it, and is deleted
/// right after.
/// </summary>
public static class SystemUnpackTask
{
    /// <summary>Task Scheduler folder under the root folder, shared with the background check.</summary>
    public const string Folder = ProductInfo.AsciiName;

    /// <summary>WHY one fixed name: a task left behind by a crash is replaced by the next run instead of piling up.</summary>
    public const string Name = "Unpack driver package";

    /// <summary>The account the task runs as: LocalSystem's well-known SID.</summary>
    public const string LocalSystemSid = "S-1-5-18";

    /// <summary>WHY: Task Scheduler stops the program after this even if DYDUŚ is gone; DYDUŚ itself waits less.</summary>
    public const string TimeLimit = "PT30M";

    private static readonly XNamespace _ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    /// <summary>
    /// The task definition: run <paramref name="program"/> with <paramref name="arguments"/> in
    /// <paramref name="workingDirectory"/>, as LocalSystem.
    /// <para>
    /// WHY every argument is refused when it has a space, a quote or a control character, instead of being quoted: a
    /// task takes one command line string, and InstallShield's launcher passes <c>/v</c> values on to msiexec with
    /// its own quoting rules. Arguments that need no quoting mean the same to every parser. DYDUŚ builds them only
    /// from fixed switches and paths in its admin-only work folder.
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException">A path is not a full path, or an argument needs quoting.</exception>
    public static string BuildXml(string program, IReadOnlyList<string> arguments, string workingDirectory)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        // WHY WindowsPath: the task always runs on Windows, and Path's rules on Linux would refuse C:\ in tests there.
        foreach (string path in new[] { program, workingDirectory })
        {
            if (!WindowsPath.IsFullyQualified(path) || path.Any(c => char.IsControl(c) || c == '"'))
            {
                throw new ArgumentException($"Not a full path: {path}");
            }
        }

        foreach (string argument in arguments)
        {
            if (argument.Length == 0 || argument.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '"'))
            {
                throw new ArgumentException($"Argument would need quoting: '{argument}'", nameof(arguments));
            }
        }

        var task = new XElement(
            _ns + "Task",
            new XAttribute("version", "1.2"),
            new XElement(
                _ns + "RegistrationInfo",
                new XElement(_ns + "Author", ProductInfo.Name),
                new XElement(_ns + "Description", $"Unpacks a signed driver package for {ProductInfo.Name} (installs nothing). Deleted right after it ran."),
                new XElement(_ns + "URI", $@"\{Folder}\{Name}")),
            new XElement(
                _ns + "Principals",
                new XElement(
                    _ns + "Principal",
                    new XAttribute("id", "Author"),
                    new XElement(_ns + "UserId", LocalSystemSid))),
            new XElement(
                _ns + "Settings",
                new XElement(_ns + "MultipleInstancesPolicy", "IgnoreNew"),
                new XElement(_ns + "DisallowStartIfOnBatteries", "false"),
                new XElement(_ns + "StopIfGoingOnBatteries", "false"),
                new XElement(_ns + "AllowHardTerminate", "true"),
                new XElement(_ns + "StartWhenAvailable", "false"),
                new XElement(_ns + "RunOnlyIfNetworkAvailable", "false"),
                new XElement(_ns + "AllowStartOnDemand", "true"),
                new XElement(_ns + "Enabled", "true"),
                // WHY visible: the user can see what DYDUŚ scheduled in Task Scheduler.
                new XElement(_ns + "Hidden", "false"),
                new XElement(_ns + "ExecutionTimeLimit", TimeLimit)),
            new XElement(
                _ns + "Actions",
                new XAttribute("Context", "Author"),
                new XElement(
                    _ns + "Exec",
                    new XElement(_ns + "Command", program),
                    new XElement(_ns + "Arguments", string.Join(' ', arguments)),
                    new XElement(_ns + "WorkingDirectory", workingDirectory))));

        var settings = new XmlWriterSettings { Indent = true, NewLineChars = "\n", OmitXmlDeclaration = false };
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        using (var writer = XmlWriter.Create(text, settings))
        {
            new XDocument(task).Save(writer);
        }

        return text.ToString();
    }
}
