using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Dydus.Core.Background;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Sources.Realtek;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The results screen: the headline, the list, what is ticked.</summary>
public sealed partial class DriversPage
{
    private readonly ObservableCollection<ResultListGroup> _groups = [];
    private CheckResults? _results;
    private bool _updatingSelection;

    /// <summary>
    /// "Only missing" was clicked and no update was ticked since. WHY kept: a background round adds rows to the list, the run
    /// looks for more at its end, and both would bring updates in that the user did not want.
    /// </summary>
    private bool _onlyMissing;

    /// <summary>Devices whose driver from DYDUŚ is gone again, by instance ID, with the entry that installed it.</summary>
    private Dictionary<string, HistoryEntry> _older = [];

    /// <summary>The line about them was closed; the next scan shows it again if they are still there.</summary>
    private bool _olderClosed;

    /// <summary>Where the shown results come from.</summary>
    private enum ResultSource
    {
        Scan,
        AcerPack,

        /// <summary>A folder opened on the Tools tab (an offline folder or a driver backup).</summary>
        Folder,
    }

    /// <summary>What the last check found; the update plan is made from it.</summary>
    /// <param name="Log">The check's steps and details log, shown again by "Show how it was checked".</param>
    /// <param name="Time">When the check ended.</param>
    private sealed record CheckResults(HardwareDump Dump, TargetPlatform Platform, CheckRun Run, CheckSteps Log, ResultSource Source, DateTimeOffset Time)
    {
        /// <summary>
        /// The install history, for the background catalog rounds. WHY kept and not read again by each round: a run on
        /// another tab saves the history by replacing its file, and that fails while the file is open here.
        /// </summary>
        public InstallHistory? History { get; init; }

        /// <summary>Windows Update has not answered yet. Its answer goes into these results, see <see cref="WaitForWindowsUpdate"/>.</summary>
        public bool WaitsForWindowsUpdate { get; init; }

        /// <summary>Instance IDs of the devices only Windows Update's late answer had a driver for.</summary>
        public IReadOnlySet<string> CameLate { get; init; } = new HashSet<string>();

        /// <summary>A graphics card could not be checked in this scan. WHY kept: the later rounds save the same log again.</summary>
        public bool CardFailed { get; init; }

        /// <summary>An update run was made from these results.</summary>
        public bool AfterRun { get; init; }

        /// <summary>Drivers the last update run could not install, by device.</summary>
        public IReadOnlyDictionary<string, HistoryEntry> Failed { get; init; } = new Dictionary<string, HistoryEntry>();

        /// <summary>Devices without a driver that appeared during the last update run.</summary>
        public int NewDevices { get; init; }

        /// <summary>Offers the background catalog rounds added.</summary>
        public int FoundLater { get; init; }

        /// <summary>The background catalog rounds ended, so nothing is left to check.</summary>
        public bool AllChecked { get; init; }

        /// <summary>A background catalog round failed, so no further one is started.</summary>
        public bool RoundFailed { get; init; }

        /// <summary>Devices the background catalog rounds still have to check.</summary>
        public int Pending => RoundFailed || WaitsForWindowsUpdate ? 0 : Unchecked;

        /// <summary>Devices the catalog was not asked about.</summary>
        public int Unchecked => Source == ResultSource.Scan && !Run.Offline ? Run.Results.Count(r => r.CatalogPending) : 0;
    }

    private IEnumerable<DriverRow> Rows => _groups.SelectMany(g => g.Rows).OfType<DriverRow>().Where(r => r.Card is null);

    /// <summary>The graphics cards that can be ticked.</summary>
    private IEnumerable<DriverRow> CardRows => _groups.SelectMany(g => g.Rows).OfType<DriverRow>().Where(r => r.Card is not null);

    /// <summary>
    /// Which offered rows to tick from the background check's found list (a file in the user's profile, read as the
    /// user). Null keeps the normal default ticks: nothing notified for drivers, or the file can't be read. WHY it can
    /// only tick: the file is writable by anything running as the user, and this app runs elevated.
    /// </summary>
    /// <param name="run">The check.</param>
    /// <param name="cards">The graphics cards with a driver to install.</param>
    private static (IReadOnlyDictionary<string, bool>? Ticks, string LogLine) FoundTicks(CheckRun run, IReadOnlyList<GpuCheck> cards, InstallHistory? history)
    {
        NotificationState state;
        try
        {
            state = EngineCalls.Current.ReadNotifications();
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, $"The notified updates could not be read, the usual ones are selected: {ex.Message}");
        }

        var settings = AppConfig.Settings;
        var ticks = FoundSelection.Ticks(
            state.Found,
            run.Results.Select(r => (r.Device.InstanceId, ResultSections.Classify(r, settings) is { } section && ResultSections.SelectedByDefault(section, settings)))
                .Concat(cards.Select(c => (c.Gpu.Device.InstanceId, history is null || !GpuUpdater.WasRolledBack(history, c)))));
        return (ticks, ticks is null
            ? "No driver updates were notified, the usual ones are selected"
            : $"Selected the updates from the notification: {ticks.Count(t => t.Value)}");
    }

    /// <param name="ticks">Instance ID to ticked for every row, or null for the default ticks.</param>
    private void ShowResults(CheckResults results, IReadOnlyDictionary<string, bool>? ticks = null)
    {
        // WHY not for the same ones: after a run they are shown again, and the choice still stands.
        _onlyMissing &= ReferenceEquals(_results, results);
        bool newCheck = !ReferenceEquals(_results?.Log, results.Log);
        if (newCheck)
        {
            StopWaiting();
        }

        _results = results;
        if (newCheck && results is { Source: ResultSource.Scan, Run.Offline: false, WaitsForWindowsUpdate: false })
        {
            // The answer the last run was waiting for: this check has it.
            Activity.WindowsUpdateAnswer = GoOnAsync();
        }

        _olderClosed = false;

        // WHY: new results are always shown anew, with their default ticks, also when they list the same drivers.
        _groups.Clear();
        BuildList(keepSelection: ticks);

        // WHY no report of the Acer pack's or a folder's results: they compare the devices with the pack or the folder
        // only, so a driver Windows Update offers would show as "no update found". The report is of the regular check.
        SaveReportItem.Visibility = results is { Source: ResultSource.Scan, Run.Offline: false } ? Visibility.Visible : Visibility.Collapsed;
        ScheduleContinue(results.Pending);
        SourceBar.Message = results.Source switch
        {
            ResultSource.Folder => _folder?.Message ?? "",
            ResultSource.AcerPack when results.Run.AcerPack is { } acer => Strings.Format("Results_FromAcerPack", acer.Model, DeviceText.Date(acer.Date)),
            _ => "",
        };
        SourceBar.IsOpen = SourceBar.Message.Length > 0;
        ResultsScroll.ChangeView(null, 0, null, disableAnimation: true);
        Show(ResultsPanel);
        FocusOn(results.Run.Offline ? TryAgainButton : ActionBar.Visibility == Visibility.Visible && UpdateButton.IsEnabled ? UpdateButton : ScanAgainButton);

        // WHY not after a folder: a weekly online check means nothing to a PC that may have no internet; the offer
        // comes after its first regular check.
        if (results is { Source: not ResultSource.Folder, Run.Offline: false })
        {
            ShowBackgroundOffer();
        }
        else if (!_offerBusy)
        {
            OfferBar.IsOpen = false;
        }
    }

    /// <summary>Back to the results of the last check, or to the start screen when there are none.</summary>
    private void ShowLastResults()
    {
        if (_results is not { } results)
        {
            Show(StartPanel);
            FocusOn(ScanButton);
            return;
        }

        Show(ResultsPanel);
        ScheduleContinue(results.Pending);
        FocusOn(ScanAgainButton);
    }

    /// <summary>
    /// Fills the groups and the headline from the last check, the graphics cards and the current settings. With
    /// <paramref name="keepSelection"/> (instance ID to ticked), rows that were listed before keep their tick.
    /// </summary>
    private void BuildList(IReadOnlyDictionary<string, bool>? keepSelection)
    {
        if (_results is not { } results)
        {
            return;
        }

        var settings = AppConfig.Settings;
        var present = results.Dump.Devices;
        var blocked = ResultGroups.Blocked(results.Run.Results, present, settings);
        var windows = RunningWindows.Now;

        // WHY the Graphics card tab's own state: a driver installed there is neither in this check nor in its history. The
        // history only grows, so the longer one is the newer one.
        var history = new[] { results.History, Graphics?.History }.MaxBy(h => h?.Entries.Count ?? -1);
        _older = present.Select(d => (d.InstanceId, Entry: DriverBack.Find(history, Graphics?.CheckOf(d)?.Gpu.Device ?? d, windows))).Where(d => d.Entry is not null)
            .ToDictionary(d => d.InstanceId, d => d.Entry!, StringComparer.OrdinalIgnoreCase);
        var rows = Enum.GetValues<ResultGroup>().ToDictionary(g => g, _ => new List<ResultRow>());
        foreach (var result in results.Run.Results)
        {
            if (ResultGroups.Of(result, blocked, settings) is { } group)
            {
                rows[group].Add(DriverRow.Create(result, group, blocked, settings, results.Failed.GetValueOrDefault(result.Device.InstanceId), OlderBack(result.Device), keepSelection));
            }
        }

        foreach (var list in rows.Values)
        {
            // WHY the storage controllers last: they are the ones the user least likely wants. WHY what came late after them: it must
            // not push away the rows the user is already reading.
            List<ResultRow> sorted = [.. list
                .OrderBy(r => r is DriverRow { Check: { } check } && results.CameLate.Contains(check.Device.InstanceId))
                .ThenBy(r => r is DriverRow { Section: ResultSection.Optional })
                .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)];
            list.Clear();
            list.AddRange(sorted);
        }

        var elsewhere = new List<ResultRow>();
        int badCards = AddCards(results, rows, elsewhere, keepSelection);
        AddOtherSources(results, elsewhere);

        bool offline = results.Run.Offline;
        var groups = new List<ResultListGroup>();

        // WHY: until Windows Update has answered, nobody knows whether these devices really have no newer driver.
        string Note(string key) => Strings.Get(results.WaitsForWindowsUpdate ? "Results_WaitingForWindowsUpdate" : key);
        void Add(string title, List<ResultRow> list, bool folded = false, string note = "")
        {
            if (list.Count > 0 && !offline)
            {
                bool hasNew = list.Any(r => r is DriverRow { HasNew: true });
                groups.Add(new ResultListGroup(Strings.Get(title), note, list, folded, hasNew));
            }
        }

        Add("Group_MissingDriver", rows[ResultGroup.MissingDriver]);
        Add("Group_Updates", rows[ResultGroup.Updates]);
        Add("Group_MissingAddon", rows[ResultGroup.MissingAddon]);
        Add("Group_NotWorking", rows[ResultGroup.NotWorking], note: Note("Group_NotWorkingNote"));
        Add("Group_NoDriverFound", rows[ResultGroup.NoDriverFound], note: Note(results.Run.Failures.Count > 0 ? "Group_NoDriverFoundNotAll" : "Group_NoDriverFoundNote"));
        Add("Group_Elsewhere", elsewhere);
        Add("Group_NotInstallable", rows[ResultGroup.NotInstallable]);
        if (!results.WaitsForWindowsUpdate)
        {
            // WHY not before: the group says about each of them that nobody has a newer driver.
            Add("Group_UpToDate", rows[ResultGroup.UpToDate], folded: true);
        }

        Add("Group_Ignored", rows[ResultGroup.Ignored], folded: true);

        foreach (var row in Rows.Concat(CardRows))
        {
            row.SelectionChanged -= OnRowTicked;
        }

        ResultListGroup.Update(_groups, groups);
        DriverRow.LinkPartners(Tickable());
        if (_onlyMissing)
        {
            TickOnlyMissing(tick: false);
        }

        foreach (var row in Rows.Concat(CardRows))
        {
            row.SelectionChanged += OnRowTicked;
        }

        int installable = rows[ResultGroup.MissingDriver].Count + rows[ResultGroup.Updates].Count + rows[ResultGroup.MissingAddon].Count;
        int unsolved = rows[ResultGroup.NotWorking].Count + rows[ResultGroup.NoDriverFound].Count + rows[ResultGroup.NotInstallable].Count + badCards;
        ResultsSummary.Text = Headline(results, rows[ResultGroup.MissingDriver].Count, rows[ResultGroup.Updates].Count, rows[ResultGroup.MissingAddon].Count, unsolved);

        // WHY hidden without internet: "Try again" in the middle of the screen does the same.
        ScanAgainButton.Visibility = offline ? Visibility.Collapsed : Visibility.Visible;
        OfflinePanel.Visibility = offline ? Visibility.Visible : Visibility.Collapsed;
        bool current = installable == 0 && ResultsSummary.Text == Strings.Get("Results_AllCurrent");
        CurrentPanel.Visibility = current ? Visibility.Visible : Visibility.Collapsed;
        CurrentRestart.Visibility = Activity.RestartDue ? Visibility.Visible : Visibility.Collapsed;
        SaveReportItem.IsEnabled = !results.WaitsForWindowsUpdate; // It would call a driver only Windows Update has "not found".
        CurrentTime.Text = Strings.Format("Results_CheckedAt", results.Time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));

        // WHY hidden: with nothing to tick it is only a dead button.
        ActionBar.Visibility = Rows.Any(r => r.IsSelectable) || CardRows.Any() ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusLine();
        UpdateSelection();
        ShowOlderBar();
    }

    /// <summary>See <see cref="DeviceText.OlderBack"/>.</summary>
    private string OlderBack(Device device) => DeviceText.OlderBack(_older.GetValueOrDefault(device.InstanceId));

    /// <summary>
    /// The line about older drivers that are back. WHY gone once Windows Update is kept away: its button leads there, and the
    /// rows still say which devices it is about. Not on Windows Home, where the setting may do nothing.
    /// </summary>
    internal void ShowOlderBar()
    {
        var settings = AppConfig.Settings;
        int count = _older.Keys.Count(id => !settings.Ignored.Any(r => r.Version is null && string.Equals(r.DeviceInstanceId, id, StringComparison.OrdinalIgnoreCase)));
        bool show = count > 0 && !_olderClosed && _results is { Source: ResultSource.Scan, Run.Offline: false }
            && (EngineCalls.Current.KeepsDriversOut() == false || !EngineCalls.Current.CanKeepDriversOut());
        OlderBar.Message = show ? Strings.Format("Results_OlderBack", count) : "";
        OlderBar.IsOpen = show;
    }

    private void OnOlderCloseClick(InfoBar sender, object args) => _olderClosed = true;

    private void OnOlderSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke(this, EventArgs.Empty);

    private static string Headline(CheckResults results, int missing, int updates, int addons, int unsolved)
    {
        if (results.Run.Offline)
        {
            return Strings.Get("Results_Offline");
        }

        var parts = new List<string>();
        if (missing > 0)
        {
            parts.Add(Strings.Count("Results_Missing", missing));
        }

        if (updates > 0)
        {
            parts.Add(Strings.Count("Results_UpdateCount", updates));
        }

        if (addons > 0)
        {
            parts.Add(Strings.Count("Results_AddonCount", addons));
        }

        // WHY other words for a folder: only its drivers were compared, no official source was asked. WHY not "up to
        // date" after a failed source or device: that would claim too much.
        return parts.Count > 0 ? string.Join(", ", parts)
            : results.Source == ResultSource.Folder ? Strings.Get("Results_FolderNoUpdates")
            : results.Unchecked > 0 || results.WaitsForWindowsUpdate ? Strings.Get("Results_NothingYet")
            : unsolved > 0 || results.Source == ResultSource.AcerPack || results.Run.Failures.Count > 0 || results.Run.Results.Any(r => r.Status == DeviceStatus.Error) ? Strings.Get("Results_NothingToInstall")
            : Strings.Get("Results_AllCurrent");
    }

    /// <summary>
    /// The quiet line under the headline: how much was checked and what is still being checked. Under it, with a warning sign,
    /// what is missing from the results or left to do. WHY apart: in one line of four sentences nobody saw the one that matters.
    /// </summary>
    private void UpdateStatusLine()
    {
        if (_results is not { } results)
        {
            return;
        }

        var run = results.Run;
        if (run.Offline)
        {
            FailedSourcesBar.IsOpen = false;
            ResultsDetail.Text = Strings.Get("Results_OfflineDetail");
            ResultsWarning.Text = "";
            ToolTipService.SetToolTip(ResultsDetail, null);
            return;
        }

        int pending = results.Pending;
        int total = run.Results.Count;
        int failed = run.Results.Count(r => r.Status == DeviceStatus.Error);
        var parts = new List<string>
        {
            results.Source == ResultSource.Folder ? Strings.Format("Results_FolderDetail", total, run.Results.Count(r => r.Status == DeviceStatus.UpToDate))
                : results.AllChecked && pending == 0 && failed == 0 ? Strings.Format("Results_AllChecked", total)
                : Strings.Format("Results_Checked", total - results.Unchecked - failed),
        };
        if (pending > 0)
        {
            parts.Add(_round is { } round
                ? Strings.Format("Results_CheckingRest", round.Done, round.Total)
                : Strings.Count("Results_LaterMinute", pending, Math.Max(1, (int)Math.Ceiling(_continueWait.TotalMinutes))));
        }

        if (results.WaitsForWindowsUpdate)
        {
            parts.Add(Strings.Get("Results_WaitingForWindowsUpdate"));
        }

        if (results.FoundLater > 0)
        {
            parts.Add(Strings.Format("Results_FoundMore", results.FoundLater));
        }

        ShowFailedSources(run);
        var warnings = new List<string>();

        // WHY not with the "up to date" panel: it says so itself, in the middle of the screen.
        if (Activity.RestartDue && CurrentPanel.Visibility != Visibility.Visible)
        {
            warnings.Add(Strings.Get("Results_RestartNeeded"));
        }

        if (results.NewDevices > 0)
        {
            warnings.Add(Strings.Format("Results_NewDevices", results.NewDevices));
        }

        ResultsDetail.Text = string.Join(" ", parts);
        ResultsWarning.Text = string.Join(" ", warnings);
        ToolTipService.SetToolTip(ResultsDetail, pending > 0 ? Strings.Get("Results_LaterWhy") : null);
    }

    private void ShowFailedSources(CheckRun run)
    {
        if (SourceText.Failed(run) is not { } failed)
        {
            FailedSourcesBar.IsOpen = false;
            return;
        }

        (FailedSourcesBar.Title, FailedSourcesBar.Message) = (failed.Line.Title, failed.Line.Why);
        FailedSourcesDetails.ShowIn(FailedSourcesBar, failed.Line.Title, failed.Rows);
        FailedSourcesBar.IsOpen = true;
    }

    /// <summary>The graphics cards of the check: first in their group, ticked like the other updates.</summary>
    /// <returns>How many cards don't work or could not be checked: with one of them the PC is not "up to date".</returns>
    private int AddCards(CheckResults results, Dictionary<ResultGroup, List<ResultRow>> rows, List<ResultRow> elsewhere, IReadOnlyDictionary<string, bool>? keepSelection)
    {
        int bad = 0;
        string? parts = results.Run.GpuComponents.Count > 0
            ? Strings.Format("Card_WithParts", string.Join(", ", results.Run.GpuComponents.Select(d => d.DisplayName)))
            : null;
        var (missing, updates) = (new List<ResultRow>(), new List<ResultRow>());
        var inFolder = CardsOfFolder(results);
        foreach (var gpu in results.Run.Gpus)
        {
            var check = CardOf(results, gpu.Device);
            if (inFolder is not null && check is not { Offer: not null })
            {
                // WHY no row: the folder has nothing for the card, and the Graphics card tab asks its maker's site, which a PC
                // without internet can't reach.
                continue;
            }

            if (inFolder is not null && (!check!.HasUpdate || !GpuChecker.CanTickInScan(check, results.Run.Gpus)))
            {
                bool problem = GpuRow.HasProblem(check.Gpu.Device);
                bool current = check.State == GpuUpdateState.UpToDate;
                bad += problem ? 1 : 0;
                (current && !problem ? rows[ResultGroup.UpToDate] : elsewhere).Add(new ActionRow
                {
                    Name = GpuRow.CardName(check.Gpu),
                    Glyph = KindIcons.Of(DeviceKind.Graphics),
                    Text = check.HasUpdate ? Strings.Get("Card_NotTogether") : !current ? GpuRow.StateText(check) : problem ? Strings.Get("Card_Problem") : OlderBack(check.Gpu.Device),
                    Versions = GpuRow.VersionOf(check),
                    Tip = parts,
                });
                continue;
            }

            if (check is { HasUpdate: true })
            {
                // WHY not with an Acer pack's or a backup's results: that install takes its drivers only from there.
                bool canTick = (results.Source == ResultSource.Scan || inFolder is not null) && Graphics is not { IsRunning: true } && GpuChecker.CanTickInScan(check, results.Run.Gpus);
                (check.State == GpuUpdateState.NotInstalled ? missing : updates).Add(canTick
                    ? CardToTick(check, parts, results, keepSelection)
                    : WaitingCard(check, parts));
                continue;
            }

            var device = check?.Gpu.Device ?? gpu.Device;
            bool fine = check is { State: GpuUpdateState.UpToDate } && !GpuRow.HasProblem(device);
            if (check is null or { Error: not null } or { NotChecked: true } || GpuRow.HasProblem(device))
            {
                bad++;
            }

            (fine ? rows[ResultGroup.UpToDate] : elsewhere).Add(new ActionRow
            {
                Name = GpuRow.CardName(check?.Gpu ?? gpu),
                Glyph = KindIcons.Of(DeviceKind.Graphics),
                Text = fine ? OlderBack(device) : check is { Error: not null, NotChecked: false } ? GpuRow.StateText(check) : Strings.Get(check switch
                {
                    null or { NotChecked: true } => "Card_NotChecked",
                    { State: GpuUpdateState.UpToDate } => "Card_Problem",
                    _ => "Card_NotOffered",
                }),
                Versions = check is null ? GpuRow.VersionOf(device) : GpuRow.VersionOf(check),
                Button = Strings.Get("Card_Open"),
                Tip = parts,
                Clicked = OpenGraphics,
            });
        }

        rows[ResultGroup.MissingDriver].InsertRange(0, missing);
        rows[ResultGroup.Updates].InsertRange(0, updates);
        return bad;
    }

    /// <summary>The cards compared with the drivers of an offline folder; null for results from anywhere else.</summary>
    private IReadOnlyList<GpuCheck>? CardsOfFolder(CheckResults results) => results.Source == ResultSource.Folder ? _folder?.Cards : null;

    /// <summary>What is known of a card in these results: from the folder they come from, otherwise what the Graphics card tab knows.</summary>
    private GpuCheck? CardOf(CheckResults results, Device device) => CardsOfFolder(results) is { } cards
        ? cards.FirstOrDefault(c => string.Equals(c.Gpu.Device.InstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase))
        : Graphics?.CheckOf(device);

    /// <summary>The row of a graphics card that is installed together with the ticked drivers.</summary>
    private DriverRow CardToTick(GpuCheck check, string? parts, CheckResults results, IReadOnlyDictionary<string, bool>? keepSelection)
    {
        bool undone = results.History is { } history && GpuUpdater.WasRolledBack(history, check);
        var failed = results.Failed.GetValueOrDefault(check.Gpu.Device.InstanceId);
        return DriverRow.Create(
            check,
            text: undone ? Strings.Get("Card_RolledBack") : check.State == GpuUpdateState.NotInstalled ? Strings.Get("Card_Missing") : "",
            note: undone ? "" : failed is null ? OlderBack(check.Gpu.Device) : Strings.Format("Row_LastTime", DeviceText.Reason(failed) ?? ""),
            parts,
            ticked: keepSelection?.TryGetValue(check.Gpu.Device.InstanceId, out bool kept) == true ? kept : !undone && failed is null);
    }

    /// <summary>A graphics card with a driver to install and a button that does it, where it can't be ticked; also in the summary of a run.</summary>
    private ActionRow WaitingCard(GpuCheck check, string? tip)
    {
        var offer = check.Offer!;
        bool nothing = check.State == GpuUpdateState.NotInstalled;
        bool running = Graphics is { IsRunning: true };
        return new ActionRow
        {
            Name = GpuRow.CardName(check.Gpu),
            Glyph = KindIcons.Of(DeviceKind.Graphics),
            Text = Strings.Get(running ? "Card_Running" : nothing ? "Card_Missing" : "Card_Update"),
            Versions = GpuRow.VersionsOf(check),
            Source = GpuRow.SourceOf(check),
            Button = Strings.Get(running ? "Card_Open" : "Card_Install"),
            IsMain = !running,
            Tip = tip,
            Clicked = () =>
            {
                OpenGraphics();

                // WHY there: the tab has the card's whole install with its progress; here it only starts. WHY looked up
                // again: the card may have got its driver since this row was made.
                if (Graphics?.CheckOf(check.Gpu.Device) is { HasUpdate: true } now)
                {
                    Graphics.Install(now);
                }
            },
        };
    }

    private void OpenGraphics() => OpenGpuTabRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Drivers DYDUŚ knows of but does not install from this list: Acer's whole-model pack, Realtek's own site.</summary>
    private void AddOtherSources(CheckResults results, List<ResultRow> elsewhere)
    {
        if (results.Run.AcerPack is { } acer && results.Source == ResultSource.Scan)
        {
            // WHY only on request: the catalog names one pack for the whole model, and checking it downloads about 2 GB.
            elsewhere.Add(new ActionRow
            {
                Name = Strings.Format("Results_AcerName", acer.Model),
                Glyph = KindIcons.Of(DeviceKind.Component),
                Text = Strings.Format("Results_AcerText", DeviceText.Date(acer.Date)),
                Button = Strings.Get("Results_AcerButton"),
                Clicked = CheckAcerPack,
            });
        }

        foreach (var note in results.Run.RealtekLanNotes)
        {
            // WHY releases and not versions: the page's package number (11.031.50) and the driver's version (1168.28...)
            // are two numberings of the same thing, so next to each other they look like a downgrade.
            int installed = RealtekLan.InstalledLine(note.InstalledVersion)?.Line ?? 0;
            elsewhere.Add(new ActionRow
            {
                Name = note.Device.DisplayName,
                Glyph = KindIcons.Of(DeviceKind.Network),
                Text = Strings.Format("Results_RealtekText", $"\"{RealtekLanPage.RowName(note.Release.Family)}\""),
                Versions = Strings.Format("Results_RealtekLines", installed, note.Release.Line),
                Source = $"realtek.com | {DeviceText.Date(note.Release.Date)}",
                Button = Strings.Get("Results_RealtekButton"),
                Clicked = () => OpenPage(RealtekLanPage.PageUri),
            });
        }
    }

    /// <summary>
    /// After a settings change or a change on the Graphics card tab: same check, new list; ticks stay. Rows without a
    /// checkbox (ignored, shared ID) are not kept, so an update that stops being ignored starts out like a new one. Not
    /// during this tab's run (its list is fixed).
    /// </summary>
    internal void RebuildList()
    {
        if (!_updating)
        {
            // A card of an offline folder got a driver on the Graphics card tab: the folder's one is compared again.
            if (_results is { History: { } known } results && CardsOfFolder(results) is { } cards && Graphics?.History is { } newer && newer.Entries.Count > known.Entries.Count)
            {
                _folder = _folder! with { Cards = GpuChecker.AfterRun(cards, [], [.. newer.Entries.Skip(known.Entries.Count)], now: null, newer) };
                _results = results with { History = newer };
            }

            BuildList(CurrentTicks());
            FillSummary();
        }
    }

    private Dictionary<string, bool> CurrentTicks() =>
        Rows.Where(r => r.IsSelectable && r.Check is not null).Select(r => (Id: r.Check!.Device.InstanceId, r.IsSelected))
            .Concat(CardRows.Select(r => (Id: r.Card!.Gpu.Device.InstanceId, r.IsSelected)))
            .ToDictionary(t => t.Id, t => t.IsSelected, StringComparer.OrdinalIgnoreCase);

    private void OnRowActionClick(object sender, RoutedEventArgs e) => ((sender as FrameworkElement)?.DataContext as ActionRow)?.Clicked?.Invoke();

    private void OnCardOptionsClick(object sender, RoutedEventArgs e) => OpenGraphics();

    private void OnCopyDetailsClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DriverRow row)
        {
            Copy(row.Details.Copy);
        }
    }

    private void OnCopyIdClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DriverRow { HardwareId: { } id })
        {
            Copy(id);
        }
    }

    private void OnWhatChangedClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DriverRow { ReleaseNotes: { } page })
        {
            OpenPage(page);
        }
    }

    private void OnSearchCatalogClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DriverRow { SearchTerm: { } term })
        {
            OpenPage(MicrosoftUpdateCatalogSource.SearchPage(term));
        }
    }

    private async void OpenPage(Uri page)
    {
        if (await WebLinks.OpenAsync(page) is { } problem)
        {
            ShowRunError(new Fault(problem));
        }
    }

    private void Copy(string text)
    {
        if (ClipboardText.TryCopy(text) is { } error)
        {
            ShowRunError(Fault.Of("Copy_Failed", error));
        }
    }

    private void OnIgnoreDeviceClick(object sender, RoutedEventArgs e) => Ignore(sender, wholeDevice: true);

    private void OnIgnoreVersionClick(object sender, RoutedEventArgs e) => Ignore(sender, wholeDevice: false);

    private void Ignore(object sender, bool wholeDevice)
    {
        if ((sender as FrameworkElement)?.DataContext is not DriverRow { Check: { Best: { } offer } check })
        {
            return;
        }

        var rule = new IgnoredUpdate(check.Device.InstanceId, check.Device.DisplayName, wholeDevice ? null : offer.Candidate.Version.ToString());
        SaveSettings(AppConfig.Settings.Ignore(rule));
    }

    private void OnStopIgnoringClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DriverRow { IgnoreRule: { } rule })
        {
            SaveSettings(AppConfig.Settings.StopIgnoring(rule));
        }
    }

    private async void OnWindowsUpdateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DriverRow row } button)
        {
            return;
        }

        button.IsEnabled = false;
        if (await WindowsUpdateList.ToggleAsync(row.InstanceId) is { } problem)
        {
            ShowRunError(problem);
        }

        button.IsEnabled = true;
    }

    private void SaveSettings(AppSettings next)
    {
        if (!AppConfig.TrySave(next, out Exception? error))
        {
            ShowRunError(Fault.Of("Error_SaveSettings", error));
        }
    }

    private void OnRowTicked(object? sender, EventArgs e) => UpdateSelection();

    private void UpdateSelection()
    {
        if (_updatingSelection)
        {
            return;
        }

        _onlyMissing &= !Tickable().Any(IsUnwantedUpdate);
        var selected = Rows.Where(r => r.IsSelected).ToList();
        var defaults = Rows.Where(r => r.IsSelectable && ResultSections.SelectedByDefault(r.Section, AppConfig.Settings)).ToList();
        var cards = CardRows.ToList();
        var chosen = cards.Where(c => c.IsSelected).Select(c => c.Card!).ToList();
        int count = selected.Count + chosen.Count;
        SelectionText.Text = count == 0 ? Strings.Get("Results_NothingSelected") : DownloadText([.. selected.Select(r => r.Check!)], chosen);

        // WHY the number on the button: it says what a click does, before the question that follows.
        bool onlyMissing = selected.All(IsMissing) && cards.Where(c => c.IsSelected).All(IsMissing);
        UpdateButton.Content = count == 0 ? Strings.Get("Results_UpdateSelected") : Strings.Count(onlyMissing ? "Results_InstallCount" : "Results_UpdateDrivers", count);
        UpdateButton.IsEnabled = count > 0;
        SelectAllBox.IsEnabled = defaults.Count + cards.Count > 0;
        var tickable = Tickable();
        OnlyMissingButton.Visibility = tickable.Any(IsMissing) && !tickable.All(IsMissing) ? Visibility.Visible : Visibility.Collapsed;
        SelectAllBox.IsChecked = defaults.Count + cards.Count > 0 && defaults.All(r => r.IsSelected) && chosen.Count == cards.Count;
    }

    /// <summary>How big the download is, as far as the sources say; only how many there are when they come from a folder.</summary>
    private string DownloadText(List<DeviceUpdateCheck> items, List<GpuCheck> cards)
    {
        if (_results is { Source: ResultSource.Folder })
        {
            return Strings.Format("Results_Selected", items.Count + cards.Count);
        }

        // WHY 0 for a card that goes in with one before it: they share one download.
        var sizes = items.Select(i => i.Best!.Candidate.SizeBytes)
            .Concat(cards.Select((c, i) => cards.Take(i).Any(o => GpuChecker.GoesInWith(o, c)) ? 0 : c.Offer!.SizeBytes)).ToList();
        long known = sizes.Sum(s => s ?? 0);
        return known == 0 ? Strings.Format("Results_Selected", sizes.Count)
            : Strings.Format(sizes.Contains(null) ? "Results_DownloadAtLeast" : "Results_Download", DeviceText.Size(known));
    }

    /// <summary>
    /// "Select recommended" covers missing drivers and recommended updates. WHY not optional ones: storage controller
    /// drivers can stop Windows from booting, so they are ticked one by one unless the user chose otherwise in Settings.
    /// </summary>
    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        bool select = SelectAllBox.IsChecked == true;
        _updatingSelection = true;
        try
        {
            foreach (var row in Rows)
            {
                if (!select)
                {
                    row.IsSelected = false;
                }
                else if (ResultSections.SelectedByDefault(row.Section, AppConfig.Settings))
                {
                    row.IsSelected = true;
                }
            }

            foreach (var card in CardRows)
            {
                card.IsSelected = select;
            }
        }
        finally
        {
            _updatingSelection = false;
        }

        UpdateSelection();
    }

    /// <summary>The device has no driver, or a graphics card only Windows' basic one.</summary>
    private static bool IsMissing(DriverRow row) =>
        row.Card is { } card ? GpuUpdateRule.HasNoVendorDriver(card.Gpu.Device) : UpdatePlanner.IsMissing(row.Check!.Device);

    private List<DriverRow> Tickable() => [.. Rows.Where(r => r.IsSelectable), .. CardRows];

    /// <summary>A ticked update for a device that works. WHY not one that goes in with a missing driver: Windows can't install one without the other.</summary>
    private static bool IsUnwantedUpdate(DriverRow row) => row.IsSelected && !IsMissing(row) && !row.GoesInWith(IsMissing);

    private void OnOnlyMissingClick(object sender, RoutedEventArgs e)
    {
        TickOnlyMissing(tick: true);
        _onlyMissing = true;
        UpdateSelection();
    }

    /// <summary>What has a working driver is unticked.</summary>
    /// <param name="tick">Also ticks what is missing, as far as it is ticked by default.</param>
    private void TickOnlyMissing(bool tick)
    {
        _updatingSelection = true;
        try
        {
            var rows = Tickable();
            foreach (var row in rows.Where(r => tick && IsMissing(r) && (r.Card is not null || ResultSections.SelectedByDefault(r.Section, AppConfig.Settings))))
            {
                row.IsSelected = true;
            }

            // WHY after the ticks: only then it is known what goes in together with a missing driver.
            foreach (var row in rows.Where(IsUnwantedUpdate).ToList())
            {
                row.IsSelected = false;
            }
        }
        finally
        {
            _updatingSelection = false;
        }
    }

    private void OnOfflineToolClick(object sender, RoutedEventArgs e) => OpenOfflineToolRequested?.Invoke(this, EventArgs.Empty);
}
