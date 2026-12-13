using Dydus.Core.Background;
using Dydus.Core.Settings;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>
/// One entry of "Skipped updates" in the Settings tab: an ignore rule of the app, or one chosen on a notification. WHY
/// one list: for the user both are "I don't want this update"; the row says where it counts.
/// </summary>
public sealed class SkippedRow
{
    private SkippedRow(string name, string what, string where, string instanceId)
    {
        Name = name;
        What = $"{what}. {where}";
        InstanceId = instanceId;
    }

    public string Name { get; }

    /// <summary>e.g. "Version 621.40. Only in notifications".</summary>
    public string What { get; }

    public string InstanceId { get; }

    public Visibility InstanceIdVisibility => InstanceId.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The app's ignore rule; null for a rule of the notifications.</summary>
    internal IgnoredUpdate? Rule { get; private init; }

    /// <summary>Takes a rule out of the notifications' file; null for a rule of the app.</summary>
    internal Func<NotificationState, NotificationState>? Undo { get; private init; }

    /// <param name="notifications">Null when the background check is off or its file could not be read.</param>
    internal static List<SkippedRow> For(IReadOnlyList<IgnoredUpdate> ignored, NotificationState? notifications)
    {
        string everywhere = Strings.Get("Settings_SkippedEverywhere");
        string onlyThere = Strings.Get("Settings_SkippedInNotifications");
        var rows = ignored
            .Select(r => new SkippedRow(r.DeviceName, WhatOf(r), everywhere, r.DeviceInstanceId) { Rule = r })
            .Concat((notifications?.Rules ?? []).Select(r => new SkippedRow(r.DeviceName, WhatOf(r), onlyThere, r.DeviceInstanceId) { Undo = s => s.StopIgnoring(r) }))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        string product = Strings.Get("Settings_RuleReleaseName");
        if (notifications is { ReleaseNotificationsOff: true })
        {
            rows.Add(new SkippedRow(product, Strings.Get("Settings_RuleReleaseOff"), onlyThere, "") { Undo = s => s with { ReleaseNotificationsOff = false } });
        }

        if (notifications?.SkippedRelease is { } skipped)
        {
            rows.Add(new SkippedRow(product, Strings.Format("Settings_IgnoredVersion", skipped), onlyThere, "") { Undo = s => s with { SkippedRelease = null } });
        }

        return rows;
    }

    private static string WhatOf(IgnoredUpdate rule) =>
        rule.Version is null ? Strings.Get("Settings_IgnoredAll") : Strings.Format("Settings_IgnoredVersion", rule.Version);
}
