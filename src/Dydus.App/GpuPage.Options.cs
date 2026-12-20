using Dydus.Core.Gpu;
using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>"Advanced options": the ticks, and "Apply", which changes them without a driver install.</summary>
public sealed partial class GpuPage
{
    private void ShowOptions()
    {
        foreach (var row in _rows)
        {
            row.ShowOptions();
        }
    }

    private void OnOptionClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { DataContext: GpuOptionItem item } box
            && !AppConfig.TrySave(AppConfig.Settings.WithOption(item.Vendor, item.Option, box.IsChecked == true), out string? error))
        {
            ShowError(Strings.Format("Error_SaveSettings", error ?? ""));
            ShowOptions();
        }
    }

    private static List<GpuVendor> RestartFirst(InstallHistory? history) => history is null
        ? []
        : [.. Enum.GetValues<GpuVendor>().Where(v => GpuOptionRun.DriverWaitsForRestart(history, v, Activity.WindowsStarted))];

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is GpuRow { CanApply: true } row)
        {
            ApplyOptions(row);
        }
    }

    /// <summary>Reads what has to change, asks, then changes it.</summary>
    private async void ApplyOptions(GpuRow row)
    {
        if (IsRunning || Dialogs.AnyOpen)
        {
            return;
        }

        // WHY read once: what the question shows is what gets changed.
        var card = row.Check.Gpu;
        var chosen = AppConfig.Settings.OptionsFor(card.Vendor);
        string physX = chosen.Contains(GpuOption.PhysX) && row.Check.HasUpdate ? Strings.Get("Options_PhysXLater") : "";
        ErrorBar.IsOpen = false;
        row.ShowApply(reading: true, result: null);
        IReadOnlyList<GpuOptionChange> changes;
        try
        {
            changes = await Task.Run(() => EngineCalls.Current.OpenHistory(out string? error) is { } file
                ? EngineCalls.Current.FindOptionChanges(card, chosen, file.Current)
                : throw new IOException(error));
        }
        catch (Exception ex)
        {
            // WHY every exception: this is an async void handler, so anything escaping it ends the app.
            row.ShowApply(reading: false, result: null);
            ShowError(Strings.Format("Options_ReadFailed", ex.Message));
            return;
        }

        row.ShowApply(reading: false, changes.Count > 0 ? null : $"{Strings.Get("Options_NothingToApply")} {physX}".TrimEnd());

        // WHY checked again: an install, a new check or another question may have come up while Windows was read.
        if (changes.Count == 0 || IsRunning || Dialogs.AnyOpen || ResultsPanel.Visibility != Visibility.Visible || !await ConfirmOptionsAsync(changes, physX))
        {
            return;
        }

        // WHY the card too: a rollback that ended behind the question has changed its driver, and the list is for the old one.
        if (IsRunning || CheckOf(card.Device) is null || TakeRun() is not var (runLock, history))
        {
            return;
        }

        using var _ = runLock;
        _restartFirst = RestartFirst(history.Current);
        if (_restartFirst.Contains(card.Vendor))
        {
            // Another DYDUŚ (the command line) has installed a driver since the check. The card says so now.
            BackToCards();
            return;
        }

        var items = changes.Select(c => (c.Option, Item: new UpdateItem { Name = Strings.Get($"Option_{c.Option}"), Versions = "", Status = Strings.Get("Item_Queued") })).ToList();
        StartRunView(Strings.Get("Options_RunTitle"), "", [.. items.Select(i => i.Item)]);
        foreach (var (option, item) in items)
        {
            _waitingOptions[option] = item;
        }

        var runLog = new RunLog(LogKind.GraphicsOptions, DateTimeOffset.UtcNow);
        RunLogView.Attach(runLog);
        runLog.Line($"Advanced options of {card.Device.DisplayName}, without a driver install");
        foreach (var change in changes)
        {
            runLog.Line($"Planned: {(change.Apply ? "" : "undo ")}{GpuOptions.Name(change.Option)}");
        }

        if (await RunAsync(runLog, chosen, "Options_RunFailed", (options, progress, ct) => EngineCalls.Current.ApplyOptions(card, changes, history, options, progress, ct)) is not { } outcome)
        {
            return;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        bool complete = outcome.AllSucceeded && _waitingOptions.Count == 0;
        foreach (var item in _waitingOptions.Values)
        {
            item.Status = Strings.Get("Option_NotChanged");
        }

        // WHY not "nothing was changed" when all of them failed: one that stopped halfway has changed something.
        RunTitle.Text = Strings.Get(
            outcome.Stop != UpdateStop.Completed ? "Options_NothingChanged"
            : complete ? "Options_DoneTitle"
            : "Options_SomeFailed");
        RunStatus.Text = RunText.NextStep(outcome);
        EndRunView(outcome);
    }

    private async Task<bool> ConfirmOptionsAsync(IReadOnlyList<GpuOptionChange> changes, string physX)
    {
        var content = new StackPanel { Spacing = 12, MaxWidth = 520 };
        void Add(string heading, bool apply)
        {
            if (changes.Any(c => c.Apply == apply))
            {
                // WHY the other name for what is undone: "Disable Ansel" under "Will be undone" could be read both ways.
                content.Children.Add(Dialogs.Text(Strings.Get(heading) + string.Concat(
                    changes.Where(c => c.Apply == apply).Select(c => "\n- " + Strings.Get(apply ? $"Option_{c.Option}" : $"Option_{c.Option}_Done")))));
            }
        }

        Add("Options_ConfirmApply", apply: true);
        Add("Options_ConfirmTakeBack", apply: false);
        string body = Strings.Get("Options_ConfirmBody");
        if (changes.Any(c => c.Option == GpuOption.AudioSleepOff))
        {
            body += " " + Strings.Get("Options_ConfirmAudio");
        }

        content.Children.Add(Dialogs.Text($"{body} {physX}".TrimEnd()));
        var dialog = Dialogs.Create(XamlRoot, Strings.Get("Options_ConfirmTitle"), content, primary: Strings.Get("Options_Apply/Content"), secondary: null, close: Strings.Get("Dialog_Cancel"));
        dialog.DefaultButton = ContentDialogButton.Primary;
        Dialogs.AddBattery(dialog);
        return await Dialogs.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    /// <summary>An option's result: in the row that waits for it, else (after a driver install) in a new one.</summary>
    private void ShowOption(HistoryEntry entry)
    {
        if (GpuOptionRun.OptionOf(entry) is { } option && _waitingOptions.Remove(option, out var waiting))
        {
            waiting.Done(entry);
            return;
        }

        var row = new UpdateItem { Name = OptionText.Name(entry), Versions = "" };
        row.Done(entry);
        _runItems.Add(row);
    }
}
