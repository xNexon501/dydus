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

    public static NotifierExit Handle(IDictionary<string, string> arguments)
    {
        if (NotificationAction.Parse(new Dictionary<string, string>(arguments, StringComparer.Ordinal)) is not { } action)
        {
            return NotifierExit.BadArguments;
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

    private static NotifierExit Change(NotificationAction action)
    {
        try
        {
            NotificationFile.Update(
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
            return NotifierExit.Ok;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            return NotifierExit.Failed;
        }
    }

    /// <summary>Starts the app next to the notifier with <c>--install-found &lt;tab&gt;</c>.</summary>
    private static NotifierExit StartApp(string tab)
    {
        string app = Path.Combine(AppContext.BaseDirectory, BackgroundCommands.AppFileName);
        if (!File.Exists(app))
        {
            return NotifierExit.Failed;
        }

        // WHY the shell: the app's manifest asks for admin rights, and only ShellExecute shows the UAC prompt for it
        // (CreateProcess fails with ERROR_ELEVATION_REQUIRED).
        var start = new ProcessStartInfo(app) { UseShellExecute = true };
        start.ArgumentList.Add(BackgroundCommands.InstallFound);
        start.ArgumentList.Add(tab);
        return Start(start);
    }

    /// <summary>Opens a page in the user's browser. The notifier isn't elevated, so neither is the browser.</summary>
    private static NotifierExit Open(string url) => Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static NotifierExit Start(ProcessStartInfo start)
    {
        try
        {
            Process.Start(start)?.Dispose();
            return NotifierExit.Ok;
        }
        catch (Win32Exception)
        {
            // Also the user answering "No" to the UAC prompt (ERROR_CANCELLED).
            return NotifierExit.Failed;
        }
    }
}
