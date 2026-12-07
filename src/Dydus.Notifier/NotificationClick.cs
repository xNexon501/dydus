using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Engine;

namespace Dydus.Notifier;

/// <summary>A click on a notification or one of its buttons.</summary>
internal static class NotificationClick
{
    /// <summary>
    /// WHY "latest" and not the release the notification named: a fixed page of this project needs no check, and it
    /// shows the newest release, the one to install anyway.
    /// </summary>
    private const string ReleasePage = ProductInfo.RepositoryUrl + "/releases/latest";

    public static ExitCode Handle(IDictionary<string, string> arguments)
    {
        if (NotificationAction.Parse(new Dictionary<string, string>(arguments, StringComparer.Ordinal)) is not { } action)
        {
            return ExitCode.BadArguments;
        }

        switch (action.Kind)
        {
            case NotificationActionKind.InstallDrivers:
                return StartApp(BackgroundCommands.Drivers);
            case NotificationActionKind.InstallGraphicsCard:
                return StartApp(BackgroundCommands.GraphicsCard);
            case NotificationActionKind.OpenRelease:
                return Open(ReleasePage);
            default:
                return Change(action);
        }
    }

    private static ExitCode Change(NotificationAction action)
    {
        try
        {
            StateFile.Update(
                state => action.Kind switch
                {
                    NotificationActionKind.SkipDrivers => state.Skip(state.Found.Where(u => u.Kind == FoundKind.Driver)),
                    NotificationActionKind.SkipGraphicsCard => action.CardIn(state.Found) is { } card ? state.Skip([card]) : null,
                    NotificationActionKind.IgnoreGraphicsCard => action.CardIn(state.Found) is { } card ? state.Ignore(card) : null,
                    NotificationActionKind.SkipRelease => state.SkipRelease(action.Release!),
                    NotificationActionKind.NeverNotifyRelease => state with { ReleaseNotificationsOff = true },
                    _ => null,
                },
                resetUnreadable: false);
            return ExitCode.Ok;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            return ExitCode.Failed;
        }
    }

    /// <summary>Starts the app next to the notifier with <c>--install-found &lt;tab&gt;</c>.</summary>
    private static ExitCode StartApp(string tab)
    {
        string app = Path.Combine(AppContext.BaseDirectory, BackgroundCommands.AppFileName);
        if (!File.Exists(app))
        {
            return ExitCode.Failed;
        }

        // WHY the shell: the app's manifest asks for admin rights, and only ShellExecute shows the UAC prompt for it
        // (CreateProcess fails with ERROR_ELEVATION_REQUIRED).
        var start = new ProcessStartInfo(app) { UseShellExecute = true };
        start.ArgumentList.Add(BackgroundCommands.InstallFound);
        start.ArgumentList.Add(tab);
        return Start(start);
    }

    /// <summary>Opens a page in the user's browser. The notifier isn't elevated, so neither is the browser.</summary>
    private static ExitCode Open(string url) => Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static ExitCode Start(ProcessStartInfo start)
    {
        try
        {
            Process.Start(start)?.Dispose();
            return ExitCode.Ok;
        }
        catch (Win32Exception)
        {
            // Also the user answering "No" to the UAC prompt (ERROR_CANCELLED).
            return ExitCode.Failed;
        }
    }
}
