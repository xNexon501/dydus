using System.Globalization;
using Dydus.Core.History;
using Dydus.Engine;
using Dydus.Windows;

namespace Dydus.Cli;

/// <summary><c>dydus history</c> and <c>dydus rollback &lt;id&gt;</c>.</summary>
internal static class HistoryCommands
{
    /// <summary>The install history, or null after printing why it can't be trusted or read.</summary>
    internal static HistoryFile? OpenHistory()
    {
        if (HistoryFile.TryOpen(out var error) is { } history)
        {
            return history;
        }

        Console.Error.WriteLine($"Error: the install history can't be read: {error?.Message}");
        Console.Error.WriteLine("Nothing was changed. Move the file away (or delete it) to start a new history.");
        return null;
    }

    public static int History(string[] options)
    {
        bool json = false;
        foreach (string option in options)
        {
            if (option != "--json")
            {
                Console.Error.WriteLine($"Unknown option: {option}. Run 'dydus --help' for usage.");
                return 1;
            }

            json = true;
        }

        if (!Elevation.IsElevated())
        {
            // The history lives in a folder only administrators can read (it sits next to the backups).
            Console.Error.WriteLine("Error: 'dydus history' needs an administrator terminal (Run as administrator).");
            return 4;
        }

        if (OpenHistory() is not { } file)
        {
            return 2;
        }

        var history = file.Current;
        if (json)
        {
            Console.WriteLine(history.Serialize());
            return 0;
        }

        if (history.Entries.Count == 0)
        {
            Console.WriteLine("No driver installs yet.");
            return 0;
        }

        foreach (var e in history.Entries)
        {
            string when = e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            Console.WriteLine($"{e.Id}  {when}  {e.Result}  {e.DeviceName}: {LogLines.Versions(e)}");
            if (e.Message is not null)
            {
                Console.WriteLine($"     {e.Message}");
            }
        }

        return 0;
    }

    public static int Rollback(string[] options)
    {
        string? id = null;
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
            else
            {
                Console.Error.WriteLine($"Unknown option: {option}. Run 'dydus --help' for usage.");
                return 1;
            }
        }

        if (id is null)
        {
            Console.Error.WriteLine("Usage: dydus rollback <id> [--yes]. 'dydus history' lists the IDs.");
            return 1;
        }

        if (!Elevation.IsElevated())
        {
            Console.Error.WriteLine("Error: 'dydus rollback' installs a driver and needs an administrator terminal (Run as administrator).");
            return 4;
        }

        using var runLock = RunLock.TryTake();
        if (runLock is null)
        {
            Console.Error.WriteLine(UpdateCommand.LockHeldMessage);
            return 2;
        }

        if (OpenHistory() is not { } history)
        {
            return 2;
        }

        if (history.Current.Entries.FirstOrDefault(e => e.Id == id) is { } chosen && GpuOptionRun.CanUndo(history.Current, chosen))
        {
            return UndoOption(history, chosen, yes);
        }

        if (Engine.Rollback.Prepare(history.Current, id, out var problem) is not { } plan)
        {
            Console.Error.WriteLine($"Error: {problem!.Message}");
            return problem.InvalidRequest ? 1 : 2;
        }

        var entry = plan.Entry;
        Console.WriteLine($"Roll back {entry.DeviceName}: {entry.New.Version ?? "(new driver)"} -> {entry.Old.Version} ({Path.GetFileName(plan.InfPath)})");
        if (!plan.RevocationChecked)
        {
            Console.WriteLine("Note: the old driver's signature is valid, but whether its certificate was revoked could not be checked (no connection to the certificate servers).");
        }

        if (Engine.Rollback.TakesAlong(entry, DeviceScanner.Scan()) is { Count: > 0 } along)
        {
            Console.WriteLine($"Windows also puts it back on: {string.Join(", ", along.Select(d => d.DisplayName))}");
        }

        if (!yes && !Confirm())
        {
            Console.WriteLine("Nothing changed.");
            return 0;
        }

        var outcome = Engine.Rollback.Run(plan, history);
        Console.WriteLine(outcome.Succeeded
            ? $"Rolled back to {entry.Old.Version}." + (outcome.RebootRequired ? " Restart Windows to finish." : "")
            : $"Rollback FAILED: {outcome.Entry.Message}");
        if (outcome.WindowsLog is { } said)
        {
            Console.Error.WriteLine(LogLines.WindowsSaid(said));
        }

        foreach (var other in outcome.Others)
        {
            Console.WriteLine($"Rolled back with it: {other.DeviceName}, {other.Old.Version ?? "(new driver)"} -> {other.New.Version}.");
        }

        if (outcome.Warning is { } warning)
        {
            Console.Error.WriteLine($"Warning: {warning}");
        }

        return ExitCodes.With(outcome.Succeeded ? 0 : 3, outcome.RebootRequired);
    }

    private static int UndoOption(HistoryFile history, HistoryEntry entry, bool yes)
    {
        Console.WriteLine($"Undo {LogLines.Versions(entry)} ({entry.DeviceName})");
        if (!yes && !Confirm())
        {
            Console.WriteLine("Nothing changed.");
            return 0;
        }

        var outcome = GpuOptionRun.Undo(history, entry);
        Console.WriteLine(outcome.Succeeded
            ? "Undone." + (outcome.RebootRequired ? " Restart Windows to finish." : "") + " An option still ticked in the app is applied again with the next driver."
            : $"Undo FAILED: {outcome.Entry.Message}");
        return ExitCodes.With(outcome.Succeeded ? 0 : 3, outcome.RebootRequired);
    }

    internal static bool Confirm()
    {
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("No terminal to ask in; run again with --yes.");
            return false;
        }

        Console.Write("Continue? [y/N] ");
        return Console.ReadLine()?.Trim() is "y" or "Y" or "yes";
    }
}
