using System.Runtime.InteropServices;
using Windows.Win32.Foundation;
using Windows.Win32.System.TaskScheduler;

namespace Dydus.Windows;

/// <summary>What Task Scheduler reports about a registered task.</summary>
/// <param name="NextRun">Local time of the next run, or null when none is scheduled.</param>
/// <param name="LastRun">Local time of the last run, or null when it never ran.</param>
/// <param name="LastResult">The last run's exit code or Task Scheduler status (an HRESULT such as SCHED_S_TASK_HAS_NOT_RUN).</param>
/// <param name="Xml">The task definition as Task Scheduler stores it.</param>
/// <param name="Running">An instance of the task runs now.</param>
public sealed record ScheduledTaskInfo(bool Enabled, DateTime? NextRun, DateTime? LastRun, int LastResult, string Xml, bool Running);

/// <summary>A Task Scheduler call failed.</summary>
public sealed class ScheduledTaskException(string message, Exception inner) : Exception(message, inner);

/// <summary>
/// Thin COM glue over Task Scheduler 2.0 (<c>ITaskService</c>) for one task in a folder of its own under the root
/// folder. WHY the API and not schtasks.exe: no command line to build, and the definition goes in as XML unchanged.
/// </summary>
public static class ScheduledTask
{
    private const int ErrorFileNotFound = unchecked((int)0x80070002);
    private const int ErrorPathNotFound = unchecked((int)0x80070003);
    private const int ErrorDirNotEmpty = unchecked((int)0x80070091);

    /// <summary>SCHED_S_TASK_HAS_NOT_RUN: the last result of a task that never ran.</summary>
    public const int SchedTaskHasNotRun = 0x00041303;

    /// <summary>SCHED_S_TASK_RUNNING: the last result while the task runs.</summary>
    public const int SchedTaskRunning = 0x00041301;

    /// <summary>Learn (ITaskFolder::CreateFolder): "will return 0x800700b7 if the folder ... already exists".</summary>
    private const int ErrorAlreadyExists = unchecked((int)0x800700B7);

    /// <summary>
    /// Creates or replaces <paramref name="name"/> in <paramref name="folder"/> (created when missing) from
    /// <paramref name="xml"/>. The definition's own principal says who it runs as.
    /// </summary>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused the folder or the definition.</exception>
    public static void Register(string folder, string name, string xml) =>
        // WHY no user, password or SDDL: the XML's principal (the logged-on user, interactive token, least privilege)
        // decides; an interactive-token task needs no password (Learn: "User must already be logged on").
        Register(folder, name, xml, null, TASK_LOGON_TYPE.TASK_LOGON_INTERACTIVE_TOKEN);

    /// <summary>
    /// Creates or replaces a task that runs as LocalSystem (<paramref name="xml"/>'s principal must name
    /// <paramref name="localSystemSid"/> too). Needs an elevated caller: Learn ("Security Contexts for Tasks") says a
    /// low-privilege process may not register a task as LocalSystem.
    /// </summary>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused the folder or the definition.</exception>
    public static void RegisterAsLocalSystem(string folder, string name, string xml, string localSystemSid) =>
        // WHY the account in the call too: Learn (same page) says the credentials given to RegisterTask overwrite the
        // XML's principal. Learn (ITaskFolder::RegisterTask): TASK_LOGON_SERVICE_ACCOUNT is the logon type for
        // "a Local System, Local Service, or Network Service account", and its password "must be an empty VARIANT".
        Register(folder, name, xml, localSystemSid, TASK_LOGON_TYPE.TASK_LOGON_SERVICE_ACCOUNT);

    private static void Register(string folder, string name, string xml, string? userId, TASK_LOGON_TYPE logonType)
    {
        CheckName(folder);
        CheckName(name);
        ArgumentException.ThrowIfNullOrEmpty(xml);
        Call($"register the task '{name}'", () =>
        {
            var target = OpenOrCreateFolder(Connect(), folder);
            using var path = new OwnedBstr(name);
            using var text = new OwnedBstr(xml);

            // A null object is marshaled as VT_EMPTY, a string as VT_BSTR.
            target.RegisterTask(
                path.Value,
                text.Value,
                (int)TASK_CREATION.TASK_CREATE_OR_UPDATE,
                userId!,
                null!,
                logonType,
                null!,
                out _);
        });
    }

    /// <summary>The task's state, or null when the task (or its folder) does not exist.</summary>
    /// <exception cref="ScheduledTaskException">Task Scheduler could not be asked.</exception>
    public static ScheduledTaskInfo? Find(string folder, string name)
    {
        CheckName(folder);
        return Read(folder, name);
    }

    /// <summary>As <see cref="Find"/>, for a task of another program that lies in the root folder.</summary>
    /// <exception cref="ScheduledTaskException">Task Scheduler could not be asked.</exception>
    public static ScheduledTaskInfo? FindInRoot(string name) => Read("", name);

    /// <summary>Deletes a task of another program from the root folder.</summary>
    /// <returns>False when the task did not exist.</returns>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused to delete it.</exception>
    public static bool DeleteFromRoot(string name)
    {
        CheckName(name);
        return Call($"delete the task '{name}'", () => OpenFolder(Connect(), "") is { } root && DeleteTask(root, name));
    }

    private static ScheduledTaskInfo? Read(string folder, string name)
    {
        CheckName(name);
        return Call($"read the task '{name}'", () =>
        {
            if (OpenTask(Connect(), folder, name) is not { } task)
            {
                return null;
            }

            return new ScheduledTaskInfo(
                task.Enabled != VARIANT_BOOL.VARIANT_FALSE,
                FromOleDate(task.NextRunTime),
                // WHY: a task that never ran still reports a last run time (30 Nov 1999, seen live); the result
                // code is what says it never ran.
                task.LastTaskResult == SchedTaskHasNotRun ? null : FromOleDate(task.LastRunTime),
                task.LastTaskResult,
                Take(task.Xml) ?? "",
                task.State == TASK_STATE.TASK_STATE_RUNNING);
        });
    }

    /// <summary>Starts the task now, as its principal (not as the caller).</summary>
    /// <returns>False when the task does not exist.</returns>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused to start it (e.g. it is disabled).</exception>
    public static bool Run(string folder, string name)
    {
        CheckName(folder);
        CheckName(name);
        return Call($"start the task '{name}'", () =>
        {
            if (OpenTask(Connect(), folder, name) is not { } task)
            {
                return false;
            }

            // Learn (IRegisteredTask::Run): "To not specify any parameter values for the task actions, set this
            // parameter to VT_NULL or VT_EMPTY." A null object is marshaled as VT_EMPTY.
            task.Run(null!, out _);
            return true;
        });
    }

    /// <summary>Stops every running instance of the task.</summary>
    /// <returns>False when the task does not exist.</returns>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused.</exception>
    public static bool Stop(string folder, string name)
    {
        CheckName(folder);
        CheckName(name);
        return Call($"stop the task '{name}'", () =>
        {
            if (OpenTask(Connect(), folder, name) is not { } task)
            {
                return false;
            }

            // Learn (IRegisteredTask::Stop): "stops all instances of the task"; flags "Reserved. Must be zero."
            task.Stop(0);
            return true;
        });
    }

    /// <summary>Deletes the task, then its folder when nothing else is in it.</summary>
    /// <returns>False when the task did not exist.</returns>
    /// <exception cref="ScheduledTaskException">Task Scheduler refused to delete it.</exception>
    public static bool Delete(string folder, string name)
    {
        CheckName(folder);
        CheckName(name);
        return Call($"delete the task '{name}'", () =>
        {
            var service = Connect();
            if (OpenFolder(service, folder) is not { } target)
            {
                return false;
            }

            bool deleted = DeleteTask(target, name);

            // WHY: an empty folder of ours left in Task Scheduler's tree after the feature is turned off is clutter.
            // A folder that still holds something (a task someone else put there) is not empty and stays.
            if (OpenFolder(service, "") is { } root)
            {
                using var sub = new OwnedBstr(folder);
                try
                {
                    root.DeleteFolder(sub.Value, 0);
                }
                catch (Exception ex) when (ex.HResult == ErrorDirNotEmpty || IsNotFound(ex))
                {
                    // Kept: not empty, or already gone.
                }
            }

            return deleted;
        });
    }

    private static bool DeleteTask(ITaskFolder folder, string name)
    {
        using var path = new OwnedBstr(name);
        try
        {
            folder.DeleteTask(path.Value, 0);
            return true;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return false;
        }
    }

    private static ITaskService Connect()
    {
        var service = (ITaskService)new global::Windows.Win32.System.TaskScheduler.TaskScheduler();

        // Learn (ITaskService::Connect): an empty server name means the local computer, no user and password
        // means the current token.
        service.Connect(null!, null!, null!, null!);
        return service;
    }

    /// <summary>The folder <c>\<paramref name="name"/></c>, or the root folder for "", or null when it does not exist.</summary>
    private static ITaskFolder? OpenFolder(ITaskService service, string name)
    {
        using var path = new OwnedBstr(@"\" + name);
        try
        {
            service.GetFolder(path.Value, out var folder);
            return folder;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    private static ITaskFolder OpenOrCreateFolder(ITaskService service, string name)
    {
        if (OpenFolder(service, name) is { } existing)
        {
            return existing;
        }

        var root = OpenFolder(service, "") ?? throw new InvalidOperationException("Task Scheduler has no root folder.");
        using var sub = new OwnedBstr(name);
        try
        {
            root.CreateFolder(sub.Value, null!, out var created);
            return created;
        }
        catch (Exception ex) when (ex.HResult == ErrorAlreadyExists && OpenFolder(service, name) is { } raced)
        {
            // Created by someone else between the two calls.
            return raced;
        }
    }

    private static IRegisteredTask? OpenTask(ITaskService service, string folder, string name)
    {
        if (OpenFolder(service, folder) is not { } target)
        {
            return null;
        }

        using var path = new OwnedBstr(name);
        try
        {
            target.GetTask(path.Value, out var task);
            return task;
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// WHY by HRESULT and not by exception type: .NET turns well-known HRESULTs from COM calls into its own exceptions
    /// (0x80070002 arrives as FileNotFoundException, not COMException).
    /// </summary>
    private static bool IsNotFound(Exception ex) => ex.HResult is ErrorFileNotFound or ErrorPathNotFound;

    /// <summary>WHY: a name with a backslash or a dot segment would reach another folder than ours.</summary>
    private static void CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains('\\', StringComparison.Ordinal) || name.Contains('/', StringComparison.Ordinal) || name is "." or "..")
        {
            throw new ArgumentException($"Not a plain task or folder name: {name}", nameof(name));
        }
    }

    private static T Call<T>(string what, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException or InvalidOperationException or ArgumentException)
        {
            throw new ScheduledTaskException($"Could not {what} (0x{ex.HResult:X8}): {ex.Message}", ex);
        }
    }

    private static void Call(string what, Action action) => Call<bool>(what, () =>
    {
        action();
        return true;
    });

    /// <summary>Task Scheduler gives times as OLE automation dates in local time; 0 means never.</summary>
    private static DateTime? FromOleDate(double value) => value > 0 ? DateTime.FromOADate(value) : null;

    /// <summary>Copies a BSTR the API handed over and frees it (the caller owns returned BSTRs).</summary>
    private static unsafe string? Take(BSTR value)
    {
        if (value.Value is null)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringBSTR((IntPtr)value.Value);
        }
        finally
        {
            Marshal.FreeBSTR((IntPtr)value.Value);
        }
    }

    /// <summary>A BSTR we allocate for an [in] parameter and free afterwards.</summary>
    private readonly struct OwnedBstr(string text) : IDisposable
    {
        public BSTR Value { get; } = new(Marshal.StringToBSTR(text));

        public unsafe void Dispose() => Marshal.FreeBSTR((IntPtr)Value.Value);
    }
}
