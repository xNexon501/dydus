using Dydus.Core.Background;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Dydus.Notifier;

/// <summary>Shows the background check's notifications.</summary>
internal static class Toasts
{
    /// <param name="release">The release to notify, or null.</param>
    public static void ShowAll(NotificationText text, NotificationPlan plan, AppVersion? release, AppVersion running)
    {
        var manager = AppNotificationManager.Default;

        // WHY remove first: a notification from an earlier check may name an update this check didn't find (installed
        // since, or skipped), and its buttons act on the found list, which now is this check's.
        manager.RemoveAllAsync().AsTask().GetAwaiter().GetResult();

        if (plan.Drivers.Count > 0)
        {
            var install = new NotificationAction(NotificationActionKind.InstallDrivers);
            Show(manager, text.Drivers(plan.Drivers), NotificationAction.DriversTag, install, [install, new NotificationAction(NotificationActionKind.SkipDrivers)]);
        }

        foreach (var card in plan.GraphicsCards)
        {
            var install = NotificationAction.InstallGraphicsCard(card);
            Show(manager, text.GraphicsCard(card), NotificationAction.GraphicsCardTag(card), install, [install, NotificationAction.SkipGraphicsCard(card), NotificationAction.IgnoreGraphicsCard(card)]);
        }

        if (release is not null)
        {
            var update = new NotificationAction(NotificationActionKind.UpdateApp);
            Show(
                manager,
                text.Release(release, running),
                NotificationAction.ReleaseTag,
                update,
                [update, new NotificationAction(NotificationActionKind.SkipRelease, Release: release), new NotificationAction(NotificationActionKind.NeverNotifyRelease)]);
        }
    }

    /// <param name="body">What a click on the notification itself does (owner's choice: the same as its first button).</param>
    /// <param name="buttons">One action per caption in <paramref name="content"/>.</param>
    private static void Show(AppNotificationManager manager, NotificationContent content, string tag, NotificationAction body, NotificationAction[] buttons)
    {
        var builder = new AppNotificationBuilder()
            .AddText(content.Title)
            .AddText(content.Body)
            .SetTag(tag);
        foreach (var (key, value) in body.Arguments)
        {
            builder.AddArgument(key, value);
        }

        foreach (var (caption, action) in content.Buttons.Zip(buttons))
        {
            var button = new AppNotificationButton(caption);
            foreach (var (key, value) in action.Arguments)
            {
                button.AddArgument(key, value);
            }

            builder.AddButton(button);
        }

        manager.Show(builder.BuildNotification());
    }
}
