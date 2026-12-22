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

    /// <summary>The newest reading of what Windows has; an older one that ends later is dropped.</summary>
    private Task? _statesRead;

    /// <summary>An option was undone on the History tab: Windows has something else now.</summary>
    internal void OnOptionUndone() => ReadStates();

    private void ReadStates()
    {
        // WHY not with settings that could not be read: saving the ticks would replace the user's file without a click.
        // The page they belong to already says so.
        var rows = AppConfig.LoadError is null && !IsRunning ? _rows.Where(r => r.CanReadStates).ToList() : [];
        if (_statesRead is not null)
        {
            // The older reading no longer answers for its rows, and they may not be read again now.
            _statesRead = null;
            foreach (var row in _rows)
            {
                row.ShowApply(reading: false, result: null);
            }
        }

        if (rows.Count > 0)
        {
            var start = new TaskCompletionSource();
            _statesRead = start.Task;
            ReadStatesAsync(rows, start);
            ReadStoreApps(rows);
        }
    }

    /// <summary>Reads what Windows has for each option, saves it as the choice and shows it on the ticks.</summary>
    private async void ReadStatesAsync(IReadOnlyList<GpuRow> rows, TaskCompletionSource done)
    {
        foreach (var row in rows)
        {
            row.ShowApply(reading: true, result: null);
        }

        var cards = rows.Select(r => r.Check.Gpu).ToList();
        string? problem = null;
        try
        {
            var states = await Task.Run(() => EngineCalls.Current.OpenHistory(out string? error) is { } file
                ? cards.Select(c => EngineCalls.Current.ReadOptionStates(c, file.Current)).ToList()
                : throw new IOException(error));

            // WHY dropped during a run: it is changing the options right now, and "Done" reads them again.
            if (_statesRead == done.Task && !IsRunning)
            {
                var settings = AppConfig.Settings;
                var next = GpuOptionStates.AsChoice(settings, [.. cards.Zip(states, (c, s) => (c.Vendor, s))]);
                if (ReferenceEquals(next, settings) || AppConfig.TrySave(next, out problem))
                {
                    foreach (var (row, state) in rows.Zip(states))
                    {
                        row.ShowStates(state);
                    }
                }
                else
                {
                    problem = Strings.Format("Error_SaveSettings", problem ?? "");
                }
            }
        }
        catch (Exception ex)
        {
            // WHY every exception: nobody awaits this, so anything escaping it ends the app.
            problem = Strings.Format("Options_ReadFailed", ex.Message);
        }

        if (_statesRead == done.Task)
        {
            _statesRead = null;
            foreach (var row in rows)
            {
                row.ShowApply(reading: false, result: null);
            }

            if (problem is not null)
            {
                ShowError(problem);
            }
        }

        done.SetResult();
    }

    private static List<GpuVendor> RestartFirst(InstallHistory? history) => history is null
        ? []
        : [.. Enum.GetValues<GpuVendor>().Where(v => GpuOptionRun.DriverWaitsForRestart(history, v, RunningWindows.Now))];

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: GpuRow { CanApply: true } row } button && !await ApplyOptionsAsync(row))
        {
            // WHY: the button is off while Windows is read, so the focus has gone on to the next control.
            ScreenFocus.Move(this, button);
        }
    }

    /// <summary>Reads what has to change, asks, then changes it. False when the page still shows the cards as before.</summary>
    private async Task<bool> ApplyOptionsAsync(GpuRow row)
    {
        if (IsRunning || Dialogs.AnyOpen)
        {
            return false;
        }

        // WHY read once: what the question shows is what gets changed.
        var card = row.Check.Gpu;
        var chosen = AppConfig.Settings.OptionsFor(card.Vendor);
        string physX = chosen.Contains(GpuOption.PhysX) && row.Check.HasUpdate ? Strings.Get("Options_PhysXLater") : "";
        ErrorBar.IsOpen = false;
        row.ShowApply(reading: true, result: null);
        IReadOnlyList<GpuOptionChange> changes;
        AmdPartOffer? parts;
        try
        {
            (changes, parts) = await Task.Run(async () =>
            {
                var file = EngineCalls.Current.OpenHistory(out string? error) ?? throw new IOException(error);
                var found = EngineCalls.Current.FindOptionChanges(card, chosen, file.Current);
                return (found, await EngineCalls.Current.FindPartOffer(card, found, file.Current, CancellationToken.None));
            });
        }
        catch (Exception ex)
        {
            // WHY every exception: this is an async void handler, so anything escaping it ends the app.
            row.ShowApply(reading: false, result: null);
            ShowError(Strings.Format("Options_ReadFailed", ex.Message));
            return false;
        }

        string partsText = parts is null ? "" : PartsText(parts);
        if (parts is { Offer: null })
        {
            // WHY left out: it could only fail, and the text says why and when the part comes back.
            changes = [.. changes.Where(c => !parts.Parts.Contains(c.Option))];
        }

        row.ShowApply(reading: false, changes.Count > 0 ? null : $"{(partsText.Length > 0 ? partsText : Strings.Get("Options_NothingToApply"))} {physX}".TrimEnd());

        // WHY checked again: an install, a new check or another question may have come up while Windows was read.
        if (changes.Count == 0 || IsRunning || Dialogs.AnyOpen || ResultsPanel.Visibility != Visibility.Visible || !await ConfirmOptionsAsync(changes, partsText, physX))
        {
            return false;
        }

        // WHY the card too: a rollback that ended behind the question has changed its driver, and the list is for the old one.
        if (IsRunning || CheckOf(card.Device) is null || TakeRun() is not var (runLock, history))
        {
            return false;
        }

        using var _ = runLock;
        _restartFirst = RestartFirst(history.Current);
        if (_restartFirst.Contains(card.Vendor))
        {
            // Another DYDUŚ (the command line) has installed a driver since the check. The card says so now.
            BackToCards();
            return true;
        }

        // WHY "Undo:" before it: "Disable noise suppression" over the download that brings it back says the opposite.
        static string NameInRun(GpuOptionChange change) =>
            change.Option == GpuOption.PhysX ? Strings.Get("Option_PhysX_Uninstall")
            : change is { Option: GpuOption.AmdSoftware, Apply: false } ? Strings.Get("Option_AmdSoftware_Uninstall")
            : change.Apply ? Strings.Get($"Option_{change.Option}")
            : Strings.Format("Options_UndoName", Strings.Get($"Option_{change.Option}"));

        // WHY the parts that are downloaded first: the download shows in the first row.
        var items = changes.OrderByDescending(c => parts?.Parts.Contains(c.Option) == true).Select(c => (c.Option, Item: new UpdateItem { Name = NameInRun(c), Versions = "", Status = Strings.Get("Item_Queued") })).ToList();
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

        if (await RunAsync(runLog, "Options_RunFailed", card: null, (options, progress, ct) => EngineCalls.Current.ApplyOptions(card, changes, parts?.Offer, history, options, progress, ct)) is not { } outcome)
        {
            return true;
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
        return true;
    }

    /// <summary>What it takes to install AMD Software and to bring back the parts nobody has a copy of, or why that can't be done now.</summary>
    private static string PartsText(AmdPartOffer parts)
    {
        string size = DeviceText.Size(parts.Offer?.SizeBytes) is { Length: > 0 } known ? known : "?";
        var texts = new List<string>();
        if (parts.Parts.Contains(GpuOption.AmdSoftware))
        {
            texts.Add(parts.Offer is { } offer ? Strings.Format("Options_AppDownload", offer.Version, size)
                : parts.Error is { } error ? Strings.Format("Options_AppNotAsked", error)
                : Strings.Get("Options_AppGone"));
        }

        string names = string.Join(", ", parts.Parts.Where(o => o != GpuOption.AmdSoftware).Select(o => Strings.Get($"Option_{o}_Part")));
        if (names.Length > 0)
        {
            texts.Add(parts.Offer is { } offer ? Strings.Format("Options_PartsDownload", names, offer.Version, size)
                : parts.Error is { } error ? Strings.Format("Options_PartsNotAsked", names, error)
                : Strings.Format("Options_PartsGone", names));
        }

        return string.Join("\n", texts);
    }

    private async Task<bool> ConfirmOptionsAsync(IReadOnlyList<GpuOptionChange> changes, string parts, string physX)
    {
        var content = new StackPanel { Spacing = 12, MaxWidth = 520 };

        // What is uninstalled has a sentence of its own below.
        var listed = changes.Where(c => c.Option != GpuOption.PhysX && c is not { Option: GpuOption.AmdSoftware, Apply: false }).ToList();
        void Add(string heading, bool apply)
        {
            if (listed.Any(c => c.Apply == apply))
            {
                // WHY the other name for what is undone: "Disable Ansel" under "Will be undone" could be read both ways.
                content.Children.Add(Dialogs.Text(Strings.Get(heading) + string.Concat(
                    listed.Where(c => c.Apply == apply).Select(c => "\n- " + Strings.Get(apply ? $"Option_{c.Option}" : $"Option_{c.Option}_Done")))));
            }
        }

        Add("Options_ConfirmApply", apply: true);
        Add("Options_ConfirmTakeBack", apply: false);
        string body = Strings.Get("Options_ConfirmBody");
        if (changes.Any(c => c.Option == GpuOption.AudioSleepOff))
        {
            body += " " + Strings.Get("Options_ConfirmAudio");
        }

        if (changes.Any(c => c.Option == GpuOption.PhysX))
        {
            content.Children.Add(Dialogs.Text(Strings.Get("Options_ConfirmPhysX")));
        }

        if (changes.Contains(new(GpuOption.AmdSoftware, Apply: false)))
        {
            content.Children.Add(Dialogs.Text(Strings.Get("Options_ConfirmAmdSoftware")));
        }

        if (parts.Length > 0)
        {
            content.Children.Add(Dialogs.Text(parts));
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
