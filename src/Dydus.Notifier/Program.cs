using System.Runtime.InteropServices;
using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Engine;
using Microsoft.Win32;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;

namespace Dydus.Notifier;

/// <summary>
/// <c>dydus-notifier.exe</c>: started by the scheduled task with <c>--check</c> (check, notify, exit) or, once while the
/// check is turned off, with <c>--unregister</c>, and by Windows when a notification is clicked (do what the click asks,
/// exit). It has no window and never stays running.
/// </summary>
public static class Program
{
    internal const string ProcessName = "dydus-notifier";

    private const int ErrorFileNotFound = unchecked((int)0x80070002);

    private static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                CrashLog.Write(() => BackgroundFiles.NotifierLogs, ex, ProcessName);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) => CrashLog.Write(() => BackgroundFiles.NotifierLogs, e.Exception, ProcessName);

        // WHY refuse rather than run: Windows drops notifications from an elevated process without an error, and the
        // files the notifier writes belong to the user. The task runs it with the user's limited token.
        if (Elevation.IsElevated())
        {
            return (int)NotifierExit.Elevated;
        }

        var manager = AppNotificationManager.Default;
        if (args is [CheckTask.UnregisterArgument])
        {
            // Learn: "If you don't intend for your app to use the app notification feature ever again, you should call
            // UnregisterAll in order to clean up the registrations in the system." No Register first: it would only
            // write the registration again.
            try
            {
                manager.UnregisterAll();
            }
            catch (Exception ex) when (ex.HResult == ErrorFileNotFound)
            {
                // Seen live: when nothing was registered (the check was turned off before it ever ran), UnregisterAll
                // fails with ERROR_FILE_NOT_FOUND after writing the app ID key. Nothing to unregister; the key goes
                // below. WHY by HRESULT: .NET turns it into FileNotFoundException, not COMException.
            }
            catch (COMException)
            {
                return (int)NotifierExit.Failed;
            }

            RemoveLeftoverAppId();
            return (int)NotifierExit.Ok;
        }

        // WHY Register for every start, and no NotificationInvoked handler: for an unpackaged app Register makes this
        // exe the COM server Windows starts for a click (seen live: "dydus-notifier.exe ----AppNotificationActivated:
        // -Embedding", activation kind AppNotification, the click's arguments in GetActivatedEventArgs). Without a
        // handler a click while a check still runs starts a new notifier too, so every click goes through one path.
        // The name and icon are what the notification's header shows (the default is the exe's file name).
        manager.Register(ProductInfo.Name, new Uri(Path.Combine(AppContext.BaseDirectory, "dydus.ico")));
        try
        {
            var activated = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activated.Kind == ExtendedActivationKind.AppNotification)
            {
                return (int)NotificationClick.Handle(((AppNotificationActivatedEventArgs)activated.Data).Arguments);
            }

            return args is [CheckTask.Argument] ? (int)CheckCommand.Run() : (int)NotifierExit.BadArguments;
        }
        finally
        {
            // Docs: call it before the process ends, so a later click starts the notifier again.
            manager.Unregister();
        }
    }

    /// <summary>
    /// Deletes the app ID keys Windows App SDK leaves behind after <c>UnregisterAll</c>. Seen live (Windows App SDK 2.7,
    /// unpackaged): <c>UnregisterAll</c> removes the COM server key, but
    /// <c>HKCU\Software\Classes\AppUserModelId\&lt;exe path with dots for backslashes&gt;</c> stays with a single value,
    /// <c>NotificationGUID</c>. WHY so careful: the key name is the SDK's own scheme, not documented, so only a key with
    /// exactly that name, no subkeys and nothing but that value is deleted. Runs as the user, in the user's own hive.
    /// </summary>
    private static void RemoveLeftoverAppId()
    {
        if (Environment.ProcessPath is not { } path)
        {
            return;
        }

        const string appIds = @"Software\Classes\AppUserModelId\";
        string key = appIds + path.Replace('\\', '.');
        try
        {
            Guid? notificationGuid;
            using (var appId = Registry.CurrentUser.OpenSubKey(key))
            {
                if (appId is null || appId.SubKeyCount > 0 || appId.GetValueNames() is not ["NotificationGUID"])
                {
                    return;
                }

                notificationGuid = Guid.TryParse(appId.GetValue("NotificationGUID") as string, out var guid) ? guid : null;
            }

            Registry.CurrentUser.DeleteSubKey(key, throwOnMissingSubKey: false);

            // Seen live too: when nothing was registered, UnregisterAll also writes an empty key named after that GUID
            // next to it (a registration's key holds the display name, icon and activator, and UnregisterAll removes
            // it). Only that key, and only while it is empty.
            if (notificationGuid is { } id)
            {
                string named = appIds + id.ToString("B").ToUpperInvariant();
                using (var leftover = Registry.CurrentUser.OpenSubKey(named))
                {
                    if (leftover is null || leftover.SubKeyCount > 0 || leftover.ValueCount > 0)
                    {
                        return;
                    }
                }

                Registry.CurrentUser.DeleteSubKey(named, throwOnMissingSubKey: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Only a leftover value; the notifications themselves are already unregistered.
        }
    }
}
