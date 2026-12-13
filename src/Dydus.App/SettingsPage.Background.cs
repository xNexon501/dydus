using System.Globalization;
using System.Text.Json;
using Dydus.Core.Background;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The Settings tab's background check section.</summary>
public sealed partial class SettingsPage
{
    private static readonly CheckFrequency[] _frequencies = [CheckFrequency.Daily, CheckFrequency.Weekly, CheckFrequency.Monthly];

    private static readonly TimeSpan _watchInterval = TimeSpan.FromSeconds(2);

    /// <summary>Failed reads in a row until following a check gives up.</summary>
    private const int MaxFailures = 5;

    private static readonly TimeSpan _startLimit = TimeSpan.FromSeconds(30);

    private BackgroundStatus? _background;

    /// <summary>What the last check found and the rules chosen on notifications; null while the check is off or unread.</summary>
    private NotificationState? _notifications;

    /// <summary>When "Check now" was clicked, until that check ended.</summary>
    private DateTime? _checkStarted;
    private bool _watching;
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
            if (EngineCalls.Current.ReadBackground() is { Kind: BackgroundTaskKind.Leftover })
            {
                unregistered = EngineCalls.Current.TurnOffBackground();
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
            await RunBackgroundAsync(() => unregistered = EngineCalls.Current.TurnOffBackground());
            WarnIfNotUnregistered(unregistered);
        }

        // The switch is an answer too: the results screen's offer is not shown after it, even when turned off. WHY
        // after the change: saving the settings writes the notifier's settings copy while the check is on, and during
        // a turn-off that write could land after the files were deleted.
        BackgroundCopy.OfferAnswered();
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
        await BackgroundCopy.Gate.WaitAsync();
        try
        {
            await RunBackgroundAsync(() => EngineCalls.Current.TurnOnBackground(frequency, () => AppConfig.Settings));
        }
        finally
        {
            BackgroundCopy.Gate.Release();
        }
    }

    private async void OnCheckNowClick(object sender, RoutedEventArgs e)
    {
        // Task Scheduler keeps the last run time in whole seconds.
        var now = DateTime.Now;
        bool started = false;
        await RunBackgroundAsync(() => started = EngineCalls.Current.StartBackgroundCheck());
        if (started)
        {
            _checkStarted = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));
            ShowChecking();
            Watch();
        }
    }

    /// <summary>
    /// Follows a running check until it ends, so the page says what it found. WHY asking every two seconds: Task
    /// Scheduler's end-of-task event is written to an event log that is off by default. Only the task is asked; the page
    /// is read and shown again once, at the end, so nothing on it moves meanwhile.
    /// </summary>
    private async void Watch()
    {
        if (_watching)
        {
            return;
        }

        _watching = true;
        try
        {
            int failures = 0;
            while (Visibility == Visibility.Visible && (Checking || _backgroundBusy))
            {
                await Task.Delay(_watchInterval);
                if (_backgroundBusy)
                {
                    // Something the user changed is being saved; that reads the state again by itself.
                    continue;
                }

                BackgroundStatus? status;
                try
                {
                    status = await Task.Run(EngineCalls.Current.ReadBackground);
                    failures = 0;
                }
                catch (Exception ex) when (BackgroundCopy.IsError(ex))
                {
                    // One failed read says nothing about the check; after a few the page is read again, which shows why.
                    if (++failures < MaxFailures)
                    {
                        continue;
                    }

                    _checkStarted = null;
                    _watching = false;
                    await RunBackgroundAsync(() => { });
                    return;
                }

                if (_backgroundBusy)
                {
                    continue;
                }

                _background = status;
                if (!Checking)
                {
                    _checkStarted = null;
                    await RunBackgroundAsync(() => { });
                }
            }
        }
        finally
        {
            _watching = false;
        }
    }

    /// <summary>
    /// Whether a check runs. WHY also the start time: right after "Check now" Task Scheduler still shows the run before
    /// it. A start that did not become a run within half a minute is given up.
    /// </summary>
    private bool Checking => _background is { Running: true }
        || (_checkStarted is { } started && !(_background?.LastRun >= started) && DateTime.Now - started < _startLimit);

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
        NotificationState? notifications = null;
        string? readError = null;
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    action();
                }
                catch (Exception ex) when (BackgroundCopy.IsError(ex))
                {
                    error = ex.Message;
                }

                try
                {
                    status = EngineCalls.Current.ReadBackground();
                    if (status is { IsOn: true })
                    {
                        notifications = EngineCalls.Current.ReadNotifications();
                    }
                }
                catch (Exception ex) when (BackgroundCopy.IsError(ex))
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
        _notifications = notifications;
        ShowBackground();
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

        // Whatever was changed, a check may run now (the scheduled one too), and the page says so until it ends.
        if (Checking)
        {
            Watch();
        }
    }

    private void ShowBackground()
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
            FrequencyCard.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            ShowSkipped();
            if (!on)
            {
                return;
            }

            FrequencyChoice.SelectedIndex = status!.Frequency is { } frequency ? Array.IndexOf(_frequencies, frequency) : -1;
            CheckNowButton.IsEnabled = status.Enabled && !Checking;
            CheckRing.IsActive = false;
            if (Checking)
            {
                ShowChecking();
                return;
            }

            string next = !status.Enabled
                ? Strings.Get("Settings_TaskDisabled")
                : status.NextRun is { } time ? Strings.Format("Settings_NextCheck", time.ToString("g", CultureInfo.CurrentCulture)) : "";
            LastCheckText.Text = $"{LastCheckLine(status)} {next}".TrimEnd();
        }
        finally
        {
            _backgroundLoading = false;
        }
    }

    private void ShowChecking()
    {
        CheckRing.IsActive = true;
        CheckNowButton.IsEnabled = false;
        LastCheckText.Text = Strings.Get("Settings_CheckStarted");
    }

    /// <summary>When the last check ran and what it found.</summary>
    private string LastCheckLine(BackgroundStatus status)
    {
        if (status.LastRun is not { } time || status.LastResult == LastCheckResult.NeverRun)
        {
            return Strings.Get("Settings_LastCheckNever");
        }

        string last = time.ToString("g", CultureInfo.CurrentCulture);
        return (status.LastResult, _notifications) switch
        {
            (LastCheckResult.Ok, { Offline: true }) => Strings.Format("Settings_LastCheckOffline", last),
            (LastCheckResult.Ok, { Found.Count: > 0 and var found }) => Strings.Format("Settings_LastCheckFound", last, found),
            (LastCheckResult.Ok, { Incomplete: true }) => Strings.Format("Settings_LastCheckIncomplete", last),
            (LastCheckResult.Ok, not null) => Strings.Format("Settings_LastCheckNothing", last),
            (LastCheckResult.Ok, null) => Strings.Format("Settings_LastCheckOk", last),
            (LastCheckResult.Failed, _) => Strings.Format("Settings_LastCheckFailed", last),
            (LastCheckResult.Elevated, _) => Strings.Format("Settings_LastCheckElevated", last),
            _ => Strings.Format("Settings_LastCheckOther", last, status.LastResultCode.ToString("X8", CultureInfo.InvariantCulture)),
        };
    }

    private void ShowBackgroundBusy(bool busy)
    {
        BackgroundRing.IsActive = busy;
        BackgroundSwitch.IsEnabled = !busy;
        FrequencyChoice.IsEnabled = !busy;
        CheckNowButton.IsEnabled = !busy;
        SkippedList.IsEnabled = !busy;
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
        await BackgroundCopy.Gate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    EngineCalls.Current.SyncBackground(() => AppConfig.Settings);
                }
                catch (ScheduledTaskException) when (knownOff)
                {
                    // Task Scheduler could not be asked, and as far as this page knows the check is off: nothing to
                    // copy, so no warning about the background check on an unrelated save.
                }
                catch (Exception ex) when (BackgroundCopy.IsError(ex))
                {
                    error = ex.Message;
                }
            });
        }
        finally
        {
            BackgroundCopy.Gate.Release();
        }

        if (error is not null)
        {
            ShowBackgroundBar(InfoBarSeverity.Warning, Strings.Format("Settings_CopyFailed", error));
        }
    }
}
