using System.Globalization;
using Dydus.Core.Background;
using Dydus.Engine;
using Dydus.Windows;

namespace Dydus.Cli;

/// <summary><c>dydus background status|on|off</c>: the background check (a Task Scheduler task that only notifies).</summary>
internal static class BackgroundCommand
{
    public static int Run(string[] options)
    {
        try
        {
            return options switch
            {
                [] or ["status"] => Status(),
                ["on"] => On(CheckFrequency.Weekly),
                ["on", "--frequency", var name] when Frequency(name) is { } frequency => On(frequency),
                ["off"] => Off(anotherAccountToo: false),
                ["off", "--uninstall"] => Uninstall(),
                _ => Usage(),
            };
        }
        catch (Exception ex) when (ex is ScheduledTaskException or IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.Text.Json.JsonException or TimeoutException)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 3;
        }
    }

    private static int Uninstall()
    {
        // The task that opens DYDUŚ once after a restart must not outlive it.
        AfterRestart.Cancel();
        return Off(anotherAccountToo: true);
    }

    private static int Usage()
    {
        Console.Error.WriteLine("Usage: dydus background [status] | on [--frequency daily|weekly|monthly] | off");
        return 1;
    }

    private static CheckFrequency? Frequency(string name) => name switch
    {
        "daily" => CheckFrequency.Daily,
        "weekly" => CheckFrequency.Weekly,
        "monthly" => CheckFrequency.Monthly,
        _ => null,
    };

    private static int Status()
    {
        if (BackgroundSchedule.Read() is not { } status)
        {
            Console.WriteLine("Background check: off");
            return 0;
        }

        switch (status.Kind)
        {
            case BackgroundTaskKind.OtherUser:
                Console.WriteLine($"Background check: on for another account on this PC ({status.OtherUser}); left alone");
                return 0;
            case BackgroundTaskKind.Leftover:
                Console.WriteLine("Background check: off, but turning it off did not finish. Run 'dydus background off' again.");
                return 0;
            case BackgroundTaskKind.Unknown:
                Console.WriteLine("Background check: an unknown task is in its place. 'dydus background off' removes it.");
                return 0;
        }

        Console.WriteLine($"Background check: on, {status.Frequency?.ToString().ToLowerInvariant()}{(status.Enabled ? "" : " (disabled in Task Scheduler, no check runs)")}");
        Console.WriteLine($"  Last check: {LastCheck(status)}");
        Console.WriteLine($"  Next check: {(status.NextRun is { } next ? Time(next) : "none scheduled")}");
        Console.WriteLine($"  Program:    {status.Command}");
        if (status.NotifierElsewhere)
        {
            Console.WriteLine($"  Note: the task runs a notifier from another folder; turn the check off and on again to use {BackgroundSchedule.NotifierPath}.");
        }

        return 0;
    }

    private static string LastCheck(BackgroundStatus status)
    {
        if (status.Running)
        {
            return "running now";
        }

        if (status.LastRun is not { } last)
        {
            return "never";
        }

        string result = status.LastResult switch
        {
            LastCheckResult.Ok => "done",
            LastCheckResult.Failed => "failed",
            LastCheckResult.Elevated => "skipped, Task Scheduler started it with admin rights (is UAC off?)",
            LastCheckResult.NeverRun => "not run yet",
            _ => $"ended with 0x{status.LastResultCode:X8}",
        };
        return $"{Time(last)}, {result}";
    }

    private static string Time(DateTime time) => time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static int On(CheckFrequency frequency)
    {
        // WHY admin: the notifier reads a copy of the settings (ignored updates, storage switch, GPU channels), and
        // the settings themselves are in a folder only an elevated process can read. Defaults in the copy would notify
        // updates the user chose to ignore.
        if (!Elevation.IsElevated())
        {
            Console.Error.WriteLine("Error: 'dydus background on' needs an administrator terminal (Run as administrator) to read the settings.");
            return 4;
        }

        var settings = SettingsFile.Load(out string? settingsError);
        if (settingsError is not null)
        {
            Console.Error.WriteLine($"Error: the settings could not be read ({settingsError}).");
            return 2;
        }

        if (!File.Exists(BackgroundSchedule.NotifierPath))
        {
            Console.Error.WriteLine("Error: the background check needs the installed DYDUŚ (the setup): the program that notifies is not next to this command line.");
            return 2;
        }

        BackgroundSchedule.TurnOn(frequency, () => settings);
        var status = BackgroundSchedule.Read();
        Console.WriteLine($"Background check: on, {frequency.ToString().ToLowerInvariant()}. It only notifies, it never installs anything.");
        if (status?.NextRun is { } next)
        {
            Console.WriteLine($"  Next check: {Time(next)}");
        }

        return 0;
    }

    private static int Off(bool anotherAccountToo)
    {
        bool unregistered = BackgroundSchedule.TurnOff(anotherAccountToo);
        Console.WriteLine("Background check: off");
        if (!unregistered)
        {
            Console.Error.WriteLine("Warning: the notification registration may be left behind (another account's, or its notifier is gone or did not finish in time).");
        }

        return 0;
    }
}
