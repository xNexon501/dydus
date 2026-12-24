using Dydus.Core.Hardware;
using Dydus.Engine;
using Dydus.Windows;

namespace Dydus.Cli;

/// <summary><c>dydus fix</c> (list devices with problems) and <c>dydus fix &lt;instance-id&gt; &lt;action&gt;</c>.</summary>
internal static class FixCommand
{
    public static int Run(string[] options)
    {
        string? id = null;
        string? actionName = null;
        bool yes = false;
        foreach (string option in options)
        {
            if (option == "--yes")
            {
                yes = true;
            }
            else if (!option.StartsWith('-') && id is null)
            {
                id = option;
            }
            else if (!option.StartsWith('-') && actionName is null)
            {
                actionName = option;
            }
            else
            {
                Console.Error.WriteLine($"Unknown option: {option}. Run 'dydus --help' for usage.");
                return 1;
            }
        }

        if (id is null)
        {
            return List();
        }

        DeviceFix? fix = actionName switch
        {
            "restart" => DeviceFix.RestartDevice,
            "reinstall" => DeviceFix.ReinstallDriver,
            "enable" => DeviceFix.Enable,
            _ => null,
        };
        if (fix is null)
        {
            Console.Error.WriteLine("Usage: dydus fix <instance-id> restart|reinstall|enable [--yes]. 'dydus fix' lists the devices.");
            return 1;
        }

        if (!Elevation.IsElevated())
        {
            Console.Error.WriteLine("Error: 'dydus fix' changes a device and needs an administrator terminal (Run as administrator).");
            return 4;
        }

        using var runLock = RunLock.TryTake();
        if (runLock is null)
        {
            Console.Error.WriteLine(UpdateCommand.LockHeldMessage);
            return 2;
        }

        var present = DeviceScanner.Scan();
        if (present.FirstOrDefault(d => string.Equals(d.InstanceId, id, StringComparison.OrdinalIgnoreCase)) is not { } device)
        {
            Console.Error.WriteLine($"Error: no present device '{id}'. 'dydus fix' lists the devices with problems.");
            return 1;
        }

        var offered = DeviceFixes.For(device, present);
        if (!offered.Contains(fix.Value))
        {
            Console.Error.WriteLine($"Error: '{actionName}' is not offered for {device.DisplayName} [{device.StatusText}]. "
                + $"Fixes: {(offered.Count == 0 ? "none" : string.Join(", ", offered.Select(Name)))}.");
            return 1;
        }

        Console.WriteLine($"{Verb(fix.Value)} {device.DisplayName} [{device.StatusText}]");
        Console.WriteLine(fix switch
        {
            DeviceFix.ReinstallDriver => "The device is uninstalled and found again; Windows picks its driver again (usually the same one, but it can pick another). It stops working for a moment.",
            DeviceFix.RestartDevice => "The device stops working for a moment.",
            _ => "The device is turned on again. It may have been turned off on purpose.",
        });
        if (!yes && !HistoryCommands.Confirm())
        {
            Console.WriteLine("Nothing changed.");
            return 0;
        }

        var outcome = DeviceFixer.Run(id, fix.Value);
        Console.WriteLine(LogLines.Fix(outcome));
        if (LogLines.FixDriverChange(outcome) is { } change)
        {
            Console.WriteLine(change);
        }

        return outcome.Result switch
        {
            DeviceFixResult.Works => 0,
            DeviceFixResult.RestartWindows => ExitCodes.RestartNeeded,
            DeviceFixResult.NotAllowed => 1,
            _ => 3,
        };
    }

    private static int List()
    {
        var present = DeviceScanner.Scan();
        var problems = DeviceFixes.Problems(present);
        if (problems.Count == 0)
        {
            Console.WriteLine("No device reports a problem.");
            return 0;
        }

        foreach (var device in problems)
        {
            var fixes = DeviceFixes.For(device, present);
            Console.WriteLine($"{device.DisplayName}{(device.IsHidden ? " (hidden)" : "")}  [{device.StatusText}]");
            Console.WriteLine($"    {device.InstanceId}");
            Console.WriteLine($"    Fixes: {(fixes.Count == 0 ? "none" : string.Join(", ", fixes.Select(Name)))}"
                + (DeviceFixes.SuggestDriverCheck(device) ? "; a newer driver may help: dydus check"
                    : DeviceFixes.HasNoFix(device) ? "; temporary, or set by Windows on purpose" : ""));
        }

        return 0;
    }

    private static string Verb(DeviceFix fix) => fix switch
    {
        DeviceFix.Enable => "Enable",
        DeviceFix.RestartDevice => "Restart",
        _ => "Reinstall the driver of",
    };

    private static string Name(DeviceFix fix) => fix switch
    {
        DeviceFix.Enable => "enable",
        DeviceFix.RestartDevice => "restart",
        DeviceFix.ReinstallDriver => "reinstall",
        _ => "restart Windows",
    };
}
