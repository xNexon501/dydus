using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Sources.MicrosoftCatalog;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// One line of the result list: a device or a graphics card with its driver (<see cref="DriverRow"/>), or something with a
/// button of its own (<see cref="ActionRow"/>).
/// </summary>
public abstract partial class ResultRow
{
    public required string Name { get; init; }

    public required string Glyph { get; init; }

    /// <summary>What the list shows of this row, to see whether it is any different in a rebuilt list.</summary>
    internal abstract string Signature { get; }

    private protected static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Picks the row's layout by its type.</summary>
public sealed partial class ResultRowTemplates : DataTemplateSelector
{
    public DataTemplate? Driver { get; set; }

    public DataTemplate? Action { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item is ActionRow ? Action : Driver;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

/// <summary>A row with a button of its own: a card that can't be ticked here, Acer's driver pack, Realtek's page.</summary>
public sealed partial class ActionRow : ResultRow
{
    public string Text { get; init; } = "";

    public Visibility TextVisibility => Show(Text.Length > 0);

    public string Versions { get; init; } = "";

    public Visibility VersionsVisibility => Show(Versions.Length > 0);

    public string Source { get; init; } = "";

    public Visibility SourceVisibility => Show(Source.Length > 0);

    public string Button { get; init; } = "";

    /// <summary>The button has the accent colour: a driver is waiting behind it.</summary>
    public bool IsMain { get; init; }

    public Style ButtonStyle => (Style)Application.Current.Resources[IsMain ? "AccentButtonStyle" : "DefaultButtonStyle"];

    /// <summary>More about the row, shown when the mouse rests on it. Null for none.</summary>
    public string? Tip { get; init; }

    internal Action? Clicked { get; init; }

    internal override string Signature => string.Join('|', Name, Text, Versions, Source, Button, IsMain);
}

/// <summary>A device or a graphics card: what it is, the driver it has and the one offered for it.</summary>
public sealed partial class DriverRow : ResultRow, INotifyPropertyChanged
{
    private bool _isSelected;

    /// <summary>
    /// Rows that are ticked and unticked together with this one: devices that share a hardware ID, so that Windows can only
    /// install their driver on all of them at once, and graphics cards that one package goes to.
    /// </summary>
    private IReadOnlyList<DriverRow> _partners = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the user ticks or unticks the row.</summary>
    internal event EventHandler? SelectionChanged;

    public KindLine Line { get; init; } = KindLine.Empty;

    /// <summary>The installed version, or "none".</summary>
    public string Old { get; init; } = "";

    public string OldDate { get; init; } = "";

    /// <summary>The offered version; empty when there is no offer.</summary>
    public string New { get; init; } = "";

    public string NewDate { get; init; } = "";

    public string Size { get; init; } = "";

    /// <summary>The list has a column for offers. WHY of the list and not of the row: the columns must stand in line.</summary>
    public bool HasNew { get; init; }

    public Visibility OldDateVisibility => Show(OldDate.Length > 0);

    public Visibility NewDateVisibility => Show(NewDate.Length > 0);

    public bool HasVersions => Old.Length + New.Length > 0;

    /// <summary>Everything in the columns as one line, for a narrow window.</summary>
    public string Versions => string.Join(", ", new[] { New.Length == 0 ? Old : Old.Length == 0 ? New : $"{Old} -> {New}", Size }.Where(t => t.Length > 0));

    /// <summary>A sentence under the kind: why the row is not ticked, what is special about the offer.</summary>
    public string Text { get; init; } = "";

    public Visibility TextVisibility => Show(Text.Length > 0);

    /// <summary>The same in the caution colour: something is wrong.</summary>
    public string Note { get; init; } = "";

    public Visibility NoteVisibility => Show(Note.Length > 0);

    public required DriverDetails Details { get; init; }

    public bool IsSelectable { get; init; }

    public Visibility CheckBoxVisibility => Show(IsSelectable);

    internal ResultSection Section { get; init; }

    /// <summary>The settings rule that hides this update; set only in the "Ignored" group.</summary>
    internal IgnoredUpdate? IgnoreRule { get; init; }

    /// <summary>"Ignore this device" / "Ignore this version" in the details: for every offered update that isn't ignored.</summary>
    public Visibility IgnoreVisibility => Show(Check is not null && IgnoreRule is null);

    /// <summary>WHY not for an add-on: a version rule is about the device's driver, and the add-on has versions of its own.</summary>
    public Visibility IgnoreVersionVisibility => Show(Check is { MissingAddons.Count: 0 } && IgnoreRule is null);

    public Visibility StopIgnoringVisibility => Show(IgnoreRule is not null);

    public string IgnoreVersionText => Check?.Best is { } offer ? Strings.Format("Row_IgnoreVersion", offer.Candidate.Version) : "";

    public required string InstanceId { get; init; }

    /// <summary>The button that hides the device's drivers in Windows Update, or shows them there again.</summary>
    public string WindowsUpdateText => WindowsUpdateList.ButtonText(InstanceId);

    public string WindowsUpdateTip => WindowsUpdateList.ButtonTip(InstanceId);

    /// <summary>The mark in Windows Update changed.</summary>
    internal void WindowsUpdateChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WindowsUpdateText)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(WindowsUpdateTip)));
    }

    /// <summary>The ID to look a driver up with; only for a device no source has a driver for.</summary>
    internal string? HardwareId { get; init; }

    public Visibility CopyIdVisibility => Show(HardwareId is not null);

    /// <summary>The PC maker's page about the offered version.</summary>
    internal Uri? ReleaseNotes { get; init; }

    public Visibility ReleaseNotesVisibility => Show(ReleaseNotes is not null);

    /// <summary>What "Search the catalog" looks for.</summary>
    internal string? SearchTerm { get; init; }

    /// <summary>The update to install when selected; null for rows without an offer and for graphics cards.</summary>
    internal DeviceUpdateCheck? Check { get; init; }

    /// <summary>The graphics card this row installs together with the ticked drivers; null for the other rows.</summary>
    internal GpuCheck? Card { get; init; }

    /// <summary>The way to a card's channel and advanced options, on its own tab.</summary>
    public Visibility CardOptionsVisibility => Show(Card is not null);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value && (IsSelectable || !value))
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
                foreach (var partner in _partners)
                {
                    partner.IsSelected = value;
                }

                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>A ticked row that is installed together with this one, and is <paramref name="which"/>.</summary>
    internal bool GoesInWith(Func<DriverRow, bool> which) => _partners.Any(p => p != this && p.IsSelected && which(p));

    internal override string Signature => string.Join('|', Name, Line, Text, Note, Versions, OldDate, NewDate, Details.Copy, IsSelectable, Card is not null);

    /// <summary>For the rows with a checkbox.</summary>
    internal static void LinkPartners(IReadOnlyList<DriverRow> rows)
    {
        List<DeviceUpdateCheck> checks = [.. rows.Select(r => r.Check).OfType<DeviceUpdateCheck>()];
        foreach (var row in rows)
        {
            if (row.Check is { } check)
            {
                var together = SharedIds.Together(check, check.Best!.MatchedId, checks);
                row._partners = together.Count == 0 ? [] : [.. rows.Where(r => r.Check is { } other && together.Contains(other))];
            }
            else
            {
                row._partners = [.. rows.Where(r => r != row && r.Card is { } other && GpuChecker.GoesInWith(row.Card!, other))];
            }
        }

        // WHY unticked when one of the cards is: it was rolled back or failed the last time, and it would get the driver with the other.
        foreach (var partner in rows.Where(r => r is { Card: not null, IsSelected: false }).SelectMany(r => r._partners).ToList())
        {
            partner.IsSelected = false;
        }
    }

    /// <param name="blocked">See <see cref="ResultGroups.Blocked"/>.</param>
    /// <param name="failed">The device's entry of the last run when its driver could not be installed then.</param>
    /// <param name="older">See <see cref="DeviceText.OlderBack"/>.</param>
    /// <param name="keepSelection">Instance ID to ticked, for rows that were listed before.</param>
    internal static DriverRow Create(
        DeviceResult result,
        ResultGroup group,
        IReadOnlyDictionary<DeviceUpdateCheck, int> blocked,
        AppSettings settings,
        HistoryEntry? failed,
        string older,
        IReadOnlyDictionary<string, bool>? keepSelection)
    {
        var device = result.Device;
        var section = ResultSections.Classify(result, settings)!.Value;
        var offer = result.Check?.Best;
        var candidate = offer?.Candidate;
        var (name, own) = DeviceText.NameOf(device, candidate);
        var kind = PackageNames.KindOf(device, candidate);
        string? hardwareId = group == ResultGroup.NoDriverFound && device.HardwareIds.Count > 0 ? device.HardwareIds[0] : null;
        string text = "";
        string note = "";
        bool selectable = offer is not null && group is not (ResultGroup.Ignored or ResultGroup.NotInstallable);
        var ignoreRule = group == ResultGroup.Ignored ? settings.IgnoreRuleFor(result.Check!) : null;
        string? addons = result.Check?.AddonNames;

        if (ignoreRule is not null)
        {
            text = ignoreRule.Version is null ? Strings.Get("Row_IgnoredDevice") : Strings.Format("Row_IgnoredVersion", ignoreRule.Version);
        }
        else if (group == ResultGroup.NotInstallable)
        {
            text = Strings.Format("Row_SharedId", blocked[result.Check!]);
        }
        else if (addons is not null)
        {
            text = Strings.Format("Row_MissingAddon", addons);
        }
        else if (result.Check is { ReplacesGeneric: true })
        {
            text = Strings.Get("Row_MakersDriver");
        }

        // WHY not "no driver" again: the group's title and the versions say it already.
        if (ProblemCodes.IsDriverProblem(device.ProblemCode) && device.ProblemCode != ProblemCodes.FailedInstall)
        {
            note = DeviceText.Problem(device)!;
        }

        if (group == ResultGroup.NoDriverFound && (result.Error is not null || result.NotChecked))
        {
            string why = Strings.Get(result.Error is not null ? "Row_CheckFailed" : "Row_NotChecked");
            note = note.Length > 0 ? $"{note}. {why}" : why;
        }

        if (selectable && failed is not null)
        {
            note = Strings.Format("Row_LastTime", DeviceText.Reason(failed) ?? "");
        }

        // WHY only without another one: a device that doesn't work says more than how it got its driver.
        if (note.Length == 0 && ignoreRule is null)
        {
            note = older;
        }

        // WHY the source only when it is not Microsoft's: nearly every row has that one, and the details name it. WHY not that a
        // storage controller is ticked by hand when the switch in Settings is on: it is ticked like the others then.
        string? more = section == ResultSection.Optional && !ResultSections.SelectedByDefault(section, settings) ? Strings.Get("Row_ManualOnly")
            : candidate is null || IsMicrosofts(candidate.Source) ? null
            : Strings.Format("Row_From", candidate.Source);
        var row = new DriverRow
        {
            Name = name,
            InstanceId = device.InstanceId,
            Glyph = KindIcons.Of(kind),

            // WHY its own name instead of the kind when it is named by its kind: the same words would stand there twice.
            Line = own is not null ? KindLine.Of(own, more) : hardwareId is not null ? KindLine.Of(hardwareId, more) : KindLine.Of(kind, candidate?.Provider ?? device.Driver?.Provider, more),
            Old = device.Driver is { } driver ? driver.Version ?? "?" : offer is null ? "" : Strings.Get("Row_None"),
            OldDate = DeviceText.RowDate(device.Driver?.Date),

            // WHY none for an add-on: the driver stays, and next to its version the add-on's would look like the driver's.
            New = candidate is null || addons is not null ? "" : candidate.Version.ToString(),
            NewDate = candidate is null || addons is not null ? "" : DeviceText.RowDate(candidate.Date),
            Size = candidate is null ? "" : DeviceText.Size(candidate.SizeBytes),
            HasNew = HasOffers(group),
            Text = text,
            Note = note,
            Details = DetailsOf(device, offer, section, result.Error),
            IsSelectable = selectable,
            Section = section,
            IgnoreRule = ignoreRule,
            HardwareId = hardwareId,
            SearchTerm = DeviceIdNames.SearchTerm(device),
            ReleaseNotes = candidate?.ReleaseNotes,
            Check = offer is null ? null : result.Check,
        };

        // WHY a failed one is not ticked again: the next run would most likely end the same way for it.
        row._isSelected = selectable && (keepSelection is not null && keepSelection.TryGetValue(device.InstanceId, out bool kept)
            ? kept
            : failed is null && ResultSections.SelectedByDefault(section, settings));
        return row;
    }

    /// <summary>The row of a graphics card that is installed together with the ticked drivers.</summary>
    /// <param name="text">See <see cref="Text"/>.</param>
    /// <param name="note">See <see cref="Note"/>.</param>
    /// <param name="parts">The other devices its package updates. Null for none.</param>
    /// <param name="ticked">Whether it starts ticked.</param>
    internal static DriverRow Create(GpuCheck check, string text, string note, string? parts, bool ticked)
    {
        var (device, offer) = (check.Gpu.Device, check.Offer!);
        var (old, @new) = GpuRow.VersionPair(check);
        string maker = GpuRow.VendorName(offer.Vendor);
        var row = new DriverRow
        {
            Name = GpuRow.NameInList(check.Gpu),
            InstanceId = device.InstanceId,
            Glyph = KindIcons.Of(DeviceKind.Graphics),
            Line = GpuUpdateRule.HasNoVendorDriver(device) ? KindLine.Of(device.DisplayName) : KindLine.Of(DeviceKind.Graphics, maker),
            Old = old,
            OldDate = DeviceText.RowDate(device.Driver?.Date),
            New = @new,
            NewDate = DeviceText.RowDate(offer.Date),
            Size = DeviceText.Size(offer.SizeBytes),
            HasNew = true,
            Text = text,
            Note = note,
            Details = DetailsOf(check, old, @new, maker, parts),
            IsSelectable = true,
            Card = check,
        };
        row._isSelected = ticked;
        return row;
    }

    /// <summary>The groups whose rows have a driver that could be installed.</summary>
    internal static bool HasOffers(ResultGroup group) =>
        group is ResultGroup.MissingDriver or ResultGroup.Updates or ResultGroup.MissingAddon or ResultGroup.NotInstallable or ResultGroup.Ignored;

    private static bool IsMicrosofts(string source) =>
        source is DriverCandidate.WindowsUpdateSourceName or MicrosoftUpdateCatalogSource.SourceName;

    private static DriverDetails DetailsOf(Device device, DriverOffer? offer, ResultSection section, string? error)
    {
        var (driver, candidate) = (device.Driver, offer?.Candidate);
        string note = section == ResultSection.Optional ? Strings.Get("Row_ManualOnlyWhy") : "";
        string? matched = offer?.MatchedId ?? driver?.MatchingDeviceId;
        List<DetailRow> rows = driver is null && candidate is null ? [] :
        [
            new(Strings.Get("Details_Version"), driver is null ? Strings.Get("Row_None") : driver.Version ?? "?", candidate?.Version.ToString() ?? ""),
            new(Strings.Get("Details_Date"), DeviceText.RowDate(driver?.Date), DeviceText.RowDate(candidate?.Date)),
            new(Strings.Get("Details_Maker"), driver?.Provider ?? "", candidate?.Provider ?? ""),
            new(Strings.Get("Details_From"), "", Join(", ", candidate?.Source, DeviceText.Size(candidate?.SizeBytes))),
        ];
        return new DriverDetails(
            Strings.Get("Details_Now"),
            Strings.Get("Details_New"),
            [.. rows.Where(r => r.Old.Length + r.New.Length > 0)],
            Facts(
                ("Details_Device", device.InstanceId),
                ("Details_Class", device.ClassDescription ?? device.ClassName),
                ("Details_MatchedId", matched),
                ("Details_Inf", InfOf(driver)),
                ("Details_Package", candidate?.Title),
                ("Details_Update", candidate?.Id),
                ("Row_CheckError", error)),
            note,
            CopyOf(device, offer, note, error));
    }

    private static DriverDetails DetailsOf(GpuCheck check, string old, string @new, string maker, string? parts)
    {
        var (driver, offer) = (check.Gpu.Device.Driver, check.Offer!);
        List<DetailRow> rows =
        [
            new(Strings.Get("Details_Version"), old, @new),
            new(Strings.Get("Details_Date"), DeviceText.RowDate(driver?.Date), DeviceText.RowDate(offer.Date)),
            new(Strings.Get("Details_Maker"), driver?.Provider ?? "", maker),
            new(Strings.Get("Details_From"), "", Join(", ", offer.DownloadFrom, DeviceText.Size(offer.SizeBytes))),
        ];
        var facts = Facts(
            ("Details_Device", check.Gpu.Device.InstanceId),
            ("Details_WindowsVersion", driver?.Version),
            ("Details_Inf", InfOf(driver)),
            ("Details_Package", offer.Name));
        string copy = string.Join('\n', rows.Select(r => $"{r.Label}: {Join(" -> ", r.Old, r.New)}").Concat(facts.Select(f => $"{f.Label}: {f.Value}")).Prepend(check.Gpu.Device.DisplayName));
        return new DriverDetails(Strings.Get("Details_Now"), Strings.Get("Details_New"), rows, facts, parts ?? "", copy);
    }

    /// <summary><c>oem74.inf (rt68cx21x64sta.inf)</c>: the number is Windows', the name is the maker's.</summary>
    private static string? InfOf(InstalledDriver? driver) =>
        driver?.OriginalInf is { } original ? $"{driver.InfPath} ({original})" : driver?.InfPath;

    private static List<DetailFact> Facts(params (string Key, string? Value)[] facts) =>
        [.. facts.Where(f => !string.IsNullOrEmpty(f.Value)).Select(f => new DetailFact(Strings.Get(f.Key), f.Value!))];

    private static string CopyOf(Device device, DriverOffer? offer, string note, string? error)
    {
        var lines = new List<string> { device.DisplayName };
        if (note.Length > 0)
        {
            lines.Add(note);
        }

        lines.Add($"{Strings.Get("Details_Device")}: {device.InstanceId}");
        lines.Add($"{Strings.Get("Details_Class")}: {device.ClassDescription ?? device.ClassName ?? "?"}");
        if (device.Driver is { } d)
        {
            lines.Add($"{Strings.Get("Details_Installed")}: {Join(", ", d.Version, DeviceText.Date(d.Date), d.Provider, InfOf(d), d.MatchingDeviceId)}");
        }

        if (offer is not null)
        {
            lines.Add($"{Strings.Get("Details_Package")}: {offer.Candidate.Title}, {DeviceText.Date(offer.Candidate.Date)}");
            lines.Add($"{Strings.Get("Details_MatchedId")}: {offer.MatchedId}");
            lines.Add($"{Strings.Get("Details_Update")}: {offer.Candidate.Source} {offer.Candidate.Id}");
        }

        if (error is not null)
        {
            lines.Add($"{Strings.Get("Row_CheckError")}: {error}");
        }

        return string.Join('\n', lines);
    }

    private static string Join(string separator, params string?[] parts) => string.Join(separator, parts.Where(p => !string.IsNullOrEmpty(p)));
}

/// <summary>One group of the result list with its title. Its rows can change while it is shown.</summary>
/// <param name="title">The group's title.</param>
/// <param name="note">A sentence under the title. Empty for none.</param>
/// <param name="rows">The rows, in display order.</param>
/// <param name="folded">Starts folded: it needs no action.</param>
/// <param name="hasNew">Its rows have an offer, so the columns get their titles.</param>
public sealed partial class ResultListGroup(string title, string note, IReadOnlyList<ResultRow> rows, bool folded, bool hasNew) : INotifyPropertyChanged
{
    private readonly ObservableCollection<ResultRow> _rows = [.. rows];

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool HasNew => hasNew;

    public string Title { get; } = title;

    public string Count => _rows.Count.ToString(CultureInfo.CurrentCulture);

    public string Note { get; private set; } = note;

    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    internal IReadOnlyList<ResultRow> Rows => _rows;

    /// <summary>The rows when the group is open, else none. WHY two lists: only a folded group has a frame around its rows.</summary>
    public IReadOnlyList<ResultRow> OpenRows => folded ? [] : _rows;

    public IReadOnlyList<ResultRow> FoldedRows => folded ? _rows : [];

    public Visibility OpenVisibility => folded ? Visibility.Collapsed : Visibility.Visible;

    public Visibility FoldedVisibility => folded ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Puts <paramref name="next"/> in the place of the shown groups; what looks the same stays as it is, with its ticks.</summary>
    internal static void Update(ObservableCollection<ResultListGroup> shown, IReadOnlyList<ResultListGroup> next)
    {
        ShownList.Update(shown, next, g => $"{g.Title}|{g.HasNew}");
        foreach (var (group, now) in shown.Zip(next))
        {
            if (group != now)
            {
                group.Note = now.Note;
                ShownList.Update(group._rows, now._rows, r => r.Signature);
                foreach (string property in (string[])[nameof(Count), nameof(Note), nameof(NoteVisibility)])
                {
                    group.PropertyChanged?.Invoke(group, new PropertyChangedEventArgs(property));
                }
            }
        }
    }
}
