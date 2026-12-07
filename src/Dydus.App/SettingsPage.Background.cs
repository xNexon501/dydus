using System.Globalization;
using System.Text.Json;
using Dydus.Core.Background;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>One rule chosen on a notification ("Skip", "Ignore", or one of the release choices), with Undo.</summary>
public sealed class NotificationRuleRow
{
    private NotificationRuleRow(string name, string what, string instanceId, Func<NotificationState, NotificationState> undo)
    {
        Name = name;
        What = what;
        InstanceId = instanceId;
        Undo = undo;
    }

    public string Name { get; }

    public string What { get; }

    public string InstanceId { get; }

    public Visibility InstanceIdVisibility => InstanceId.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    internal Func<NotificationState, NotificationState> Undo { get; }

    internal static List<NotificationRuleRow> For(NotificationState state)
    {
        var rows = state.Rules
            .Select(r => new NotificationRuleRow(
                r.DeviceName,
                r.Version is null ? Strings.Get("Settings_IgnoredAll") : Strings.Format("Settings_IgnoredVersion", r.Version),
                r.DeviceInstanceId,
                s => s.StopIgnoring(r)))
            .OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        string product = Strings.Get("Settings_RuleReleaseName");
        if (state.ReleaseNotificationsOff)
        {
            rows.Add(new NotificationRuleRow(product, Strings.Get("Settings_RuleReleaseOff"), "", s => s with { ReleaseNotificationsOff = false }));
        }

        if (state.SkippedRelease is { } skipped)
        {
            rows.Add(new NotificationRuleRow(product, Strings.Format("Settings_RuleReleaseSkipped", skipped), "", s => s with { SkippedRelease = null }));
        }

        return rows;
    }
}

/// <summary>The Settings tab's background check section.</summary>
public sealed partial class SettingsPage
{
    private static readonly CheckFrequency[] _frequencies = [CheckFrequency.Daily, CheckFrequency.Weekly, CheckFrequency.Monthly];

    /// <summary>
    /// Writes of the settings copy (after a save, and when the check is turned on) run one at a time, each with the
    /// settings current when it writes. WHY: the copy is written through a fixed temporary file, and the newest settings
    /// must win.
    /// </summary>
    private static readonly SemaphoreSlim _copyGate = new(1, 1);

    private BackgroundStatus? _background;
    private bool _backgroundBusy;
    private bool _backgroundLoading;

    /// <summary>
    /// Reads the check's state from Task Scheduler and its rules from the user's file. A turn-off that was interrupted
    /// (the app was closed while it ran) is finished here: the user already chose off.
    /// </summary>
    private async void LoadBackground()
    {
        if (_backgroundBusy)
        {
            return;
        }

        bool unregistered = true;
        await RunBackgroundAsync(() =>
        {
            if (BackgroundSchedule.Read() is { Kind: BackgroundTaskKind.Leftover })
            {
                unregistered = BackgroundSchedule.TurnOff();
            }
        });
        WarnIfNotUnregistered(unregistered);
    }

    private async void OnBackgroundToggled(object sender, RoutedEventArgs e)
    {
        if (_backgroundLoading || _backgroundBusy || BackgroundSwitch.IsOn == (_background?.IsOn ?? false))
        {
            return;
        }

        if (BackgroundSwitch.IsOn)
        {
            await TurnOnAsync(CheckFrequency.Weekly);
        }
        else
        {
            bool unregistered = true;
            await RunBackgroundAsync(() => unregistered = BackgroundSchedule.TurnOff());
            WarnIfNotUnregistered(unregistered);
        }
    }

    private async void OnFrequencyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_backgroundLoading || _backgroundBusy || _background is not { IsOn: true } || FrequencyChoice.SelectedIndex < 0)
        {
            return;
        }

        var frequency = _frequencies[FrequencyChoice.SelectedIndex];
        if (frequency != _background.Frequency)
        {
            await TurnOnAsync(frequency);
        }
    }

    private async Task TurnOnAsync(CheckFrequency frequency)
    {
        await _copyGate.WaitAsync();
        try
        {
            await RunBackgroundAsync(() => BackgroundSchedule.TurnOn(frequency, () => AppConfig.Settings));
        }
        finally
        {
            _copyGate.Release();
        }
    }

    private async void OnCheckNowClick(object sender, RoutedEventArgs e)
    {
        bool started = false;
        await RunBackgroundAsync(() => started = BackgroundSchedule.CheckNow());
        if (started)
        {
            ShowBackgroundBar(InfoBarSeverity.Informational, Strings.Get("Settings_CheckStarted"));
        }
        else if (_background is { Running: true } && !BackgroundBar.IsOpen)
        {
            ShowBackgroundBar(InfoBarSeverity.Informational, Strings.Get("Settings_CheckRunning"));
        }
    }

    private async void OnUndoRuleClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is NotificationRuleRow row)
        {
            await RunBackgroundAsync(() => NotificationFile.Update(row.Undo, resetUnreadable: false));
        }
    }

    private void WarnIfNotUnregistered(bool unregistered)
    {
        if (!unregistered && !BackgroundBar.IsOpen)
        {
            ShowBackgroundBar(InfoBarSeverity.Warning, Strings.Get("Settings_TurnedOffPartly"));
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> off the UI thread (Task Scheduler calls, waiting for the notifier), then reads the
    /// state again and shows it.
    /// </summary>
    private async Task RunBackgroundAsync(Action action)
    {
        _backgroundBusy = true;
        BackgroundBar.IsOpen = false;
        ShowBackgroundBusy(true);
        string? error = null;
        BackgroundStatus? status = null;
        NotificationState? rules = null;
        string? readError = null;
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex) when (IsBackgroundError(ex))
                {
                    error = ex.Message;
                }

                try
                {
                    status = BackgroundSchedule.Read();
                    if (status is { IsOn: true })
                    {
                        rules = NotificationFile.Read();
                    }
                }
                catch (Exception ex) when (IsBackgroundError(ex))
                {
                    readError = ex.Message;
                }
            });
        }
        finally
        {
            _backgroundBusy = false;
        }

        _background = status;
        ShowBackground(rules);
        if ((error ?? readError) is { } message)
        {
            ShowBackgroundBar(InfoBarSeverity.Error, Strings.Format("Error_Background", message));
        }
        else if (status is { Kind: BackgroundTaskKind.OtherUser })
        {
            ShowBackgroundBar(InfoBarSeverity.Informational, Strings.Format("Settings_OtherUser", status.OtherUser ?? ""));
        }
        else if (status is { IsOn: true, NotifierElsewhere: true })
        {
            ShowBackgroundBar(InfoBarSeverity.Warning, Strings.Get("Settings_NotifierElsewhere"));
        }
    }

    private static bool IsBackgroundError(Exception ex) =>
        ex is ScheduledTaskException or IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or TimeoutException or InvalidOperationException;

    private void ShowBackground(NotificationState? rules)
    {
        _backgroundLoading = true;
        try
        {
            ShowBackgroundBusy(false);
            var status = _background;
            bool on = status is { IsOn: true };
            BackgroundSwitch.IsOn = on;

            // Another account's check is left alone: the switch would replace or delete it.
            BackgroundSwitch.IsEnabled = status is not { Kind: BackgroundTaskKind.OtherUser };
            BackgroundDetails.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (!on)
            {
                return;
            }

            FrequencyChoice.SelectedIndex = status!.Frequency is { } frequency ? Array.IndexOf(_frequencies, frequency) : -1;
            var culture = CultureInfo.CurrentCulture;
            string? last = status.LastRun?.ToString("g", culture);
            LastCheckText.Text = status.Running
                ? Strings.Get("Settings_CheckRunning")
                : last is null || status.LastResult == LastCheckResult.NeverRun
                    ? Strings.Get("Settings_LastCheckNever")
                    : status.LastResult switch
                    {
                        LastCheckResult.Ok => Strings.Format("Settings_LastCheckOk", last),
                        LastCheckResult.Failed => Strings.Format("Settings_LastCheckFailed", last),
                        LastCheckResult.Elevated => Strings.Format("Settings_LastCheckElevated", last),
                        _ => Strings.Format("Settings_LastCheckOther", last, status.LastResultCode.ToString("X8", CultureInfo.InvariantCulture)),
                    };
            NextCheckText.Text = !status.Enabled
                ? Strings.Get("Settings_TaskDisabled")
                : status.NextRun is { } next ? Strings.Format("Settings_NextCheck", next.ToString("g", culture)) : "";
            NextCheckText.Visibility = NextCheckText.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            CheckNowButton.IsEnabled = status.Enabled;

            List<NotificationRuleRow> rows = rules is null ? [] : NotificationRuleRow.For(rules);
            RulesList.ItemsSource = rows;

            // No rules read (the file could not be read; the error bar says why) is not "nothing is hidden".
            RulesEmpty.Visibility = rules is not null && rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            _backgroundLoading = false;
        }
    }

    private void ShowBackgroundBusy(bool busy)
    {
        BackgroundRing.IsActive = busy;
        BackgroundSwitch.IsEnabled = !busy;
        FrequencyChoice.IsEnabled = !busy;
        CheckNowButton.IsEnabled = !busy;
        RulesList.IsEnabled = !busy;
    }

    private void ShowBackgroundBar(InfoBarSeverity severity, string message)
    {
        BackgroundBar.Severity = severity;
        BackgroundBar.Title = severity == InfoBarSeverity.Error ? Strings.Get("Error_Title") : "";
        BackgroundBar.Message = message;
        BackgroundBar.IsOpen = true;
    }

    /// <summary>
    /// After the settings were saved: updates the copy the notifier reads when the check is on. WHY in the background:
    /// it asks Task Scheduler first.
    /// </summary>
    private async void SyncBackgroundCopy()
    {
        string? error = null;
        bool knownOff = _background is not { IsOn: true };
        await _copyGate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    BackgroundSchedule.SyncSettings(() => AppConfig.Settings);
                }
                catch (ScheduledTaskException) when (knownOff)
                {
                    // Task Scheduler could not be asked, and as far as this page knows the check is off: nothing to
                    // copy, so no warning about the background check on an unrelated save.
                }
                catch (Exception ex) when (IsBackgroundError(ex))
                {
                    error = ex.Message;
                }
            });
        }
        finally
        {
            _copyGate.Release();
        }

        if (error is not null)
        {
            ShowBackgroundBar(InfoBarSeverity.Warning, Strings.Format("Settings_CopyFailed", error));
        }
    }
}
