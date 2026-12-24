using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Settings;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>One line of the result list: a device (<see cref="DeviceRow"/>), or something with a button of its own (<see cref="ActionRow"/>).</summary>
public abstract partial class ResultRow
{
    public required string Name { get; init; }

    /// <summary>What the list shows of this row, to see whether a rebuilt list is any different.</summary>
    internal abstract string Signature { get; }

    private protected static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Picks the row's layout by its type.</summary>
public sealed partial class ResultRowTemplates : DataTemplateSelector
{
    public DataTemplate? Device { get; set; }

    public DataTemplate? Action { get; set; }

    protected override DataTemplate? SelectTemplateCore(object item) => item is ActionRow ? Action : Device;

    protected override DataTemplate? SelectTemplateCore(object item, DependencyObject container) => SelectTemplateCore(item);
}

/// <summary>A row with a button of its own: a graphics card, Acer's driver pack, Realtek's page. Only a card can be ticked.</summary>
public sealed partial class ActionRow : ResultRow, INotifyPropertyChanged
{
    private bool _isSelected;

    /// <summary>The rows of the cards that get this one's driver too: they are ticked and unticked together.</summary>
    private IReadOnlyList<ActionRow> _partners = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the user ticks or unticks the row.</summary>
    internal event EventHandler? SelectionChanged;

    /// <summary>The graphics card this row installs together with the ticked drivers; null for a row without a checkbox.</summary>
    internal GpuCheck? Card { get; init; }

    public Visibility CheckBoxVisibility => Show(Card is not null);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value && Card is not null)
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

    internal static void LinkPartners(IReadOnlyList<ActionRow> cards)
    {
        foreach (var row in cards)
        {
            row._partners = [.. cards.Where(r => r != row && GpuChecker.GoesInWith(row.Card!, r.Card!))];
        }

        // WHY unticked when one of them is: it was rolled back or failed the last time, and it would get the driver with the other.
        foreach (var partner in cards.Where(r => !r.IsSelected).SelectMany(r => r._partners).ToList())
        {
            partner.IsSelected = false;
        }
    }

    public string Text { get; init; } = "";

    public Visibility TextVisibility => Show(Text.Length > 0);

    public string Versions { get; init; } = "";

    public string Source { get; init; } = "";

    public Visibility SourceVisibility => Show(Source.Length > 0);

    public string Button { get; init; } = "";

    /// <summary>The button has the accent colour: a driver is waiting behind it.</summary>
    public bool IsMain { get; init; }

    public Style ButtonStyle => (Style)Application.Current.Resources[IsMain ? "AccentButtonStyle" : "DefaultButtonStyle"];

    /// <summary>More about the row, shown when the mouse rests on it. Null for none.</summary>
    public string? Tip { get; init; }

    internal Action? Clicked { get; init; }

    internal override string Signature => string.Join('|', Name, Text, Versions, Source, Button, IsMain, Card is not null);
}

/// <summary>One device in the result list.</summary>
public sealed partial class DeviceRow : ResultRow, INotifyPropertyChanged
{
    private bool _isSelected;

    /// <summary>
    /// Rows that are ticked and unticked together with this one: Windows can only install their driver on all of them at
    /// once, because they share a hardware ID.
    /// </summary>
    private IReadOnlyList<DeviceRow> _partners = [];

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raised when the user ticks or unticks the row.</summary>
    internal event EventHandler? SelectionChanged;

    public required string Versions { get; init; }

    public string Source { get; init; } = "";

    public Visibility SourceVisibility => Show(Source.Length > 0);

    /// <summary>Quiet second line: the device's own name, or why the row is not ticked.</summary>
    public string Text { get; init; } = "";

    public Visibility TextVisibility => Show(Text.Length > 0);

    /// <summary>Second line in the caution colour: something is wrong.</summary>
    public string Note { get; init; } = "";

    public Visibility NoteVisibility => Show(Note.Length > 0);

    public required string Details { get; init; }

    public bool IsSelectable { get; init; }

    public Visibility CheckBoxVisibility => Show(IsSelectable);

    internal ResultSection Section { get; init; }

    /// <summary>The settings rule that hides this update; set only in the "Ignored" group.</summary>
    internal IgnoredUpdate? IgnoreRule { get; init; }

    /// <summary>"Ignore this device" / "Ignore this version" in the details: for every offered update that isn't ignored.</summary>
    public Visibility IgnoreVisibility => Show(Check is not null && IgnoreRule is null);

    /// <summary>WHY not for an add-on: a version rule is about the device's driver, and the add-on has versions of its own.</summary>
    public Visibility IgnoreVersionVisibility => Show(Check is not { MissingAddons.Count: > 0 });

    public Visibility StopIgnoringVisibility => Show(IgnoreRule is not null);

    public string IgnoreVersionText => Check?.Best is { } offer ? Strings.Format("Row_IgnoreVersion", offer.Candidate.Version) : "";

    /// <summary>The ID to look a driver up with; only for a device no source has a driver for.</summary>
    internal string? HardwareId { get; init; }

    public Visibility CopyIdVisibility => Show(HardwareId is not null);

    /// <summary>The update to install when selected; null for rows without an offer.</summary>
    internal DeviceUpdateCheck? Check { get; init; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value && (IsSelectable || !value))
            {
                _isSelected = value;
                OnPropertyChanged();
                foreach (var partner in _partners)
                {
                    partner.IsSelected = value;
                }

                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    internal override string Signature => string.Join('|', Name, Text, Note, Versions, Source, Details, IsSelectable);

    internal static void LinkPartners(IReadOnlyList<DeviceRow> rows)
    {
        List<DeviceUpdateCheck> checks = [.. rows.Select(r => r.Check!)];
        foreach (var row in rows)
        {
            var together = SharedIds.Together(row.Check!, row.Check!.Best!.MatchedId, checks);
            row._partners = together.Count == 0 ? [] : [.. rows.Where(r => together.Contains(r.Check!))];
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    /// <param name="blocked">See <see cref="ResultGroups.Blocked"/>.</param>
    /// <param name="failed">The device's entry of the last run when its driver could not be installed then.</param>
    /// <param name="keepSelection">Instance ID to ticked, for rows that were listed before.</param>
    internal static DeviceRow Create(
        DeviceResult result,
        ResultGroup group,
        IReadOnlyDictionary<DeviceUpdateCheck, int> blocked,
        AppSettings settings,
        HistoryEntry? failed,
        IReadOnlyDictionary<string, bool>? keepSelection)
    {
        var device = result.Device;
        var section = ResultSections.Classify(result, settings)!.Value;
        var offer = result.Check?.Best;
        var (name, own) = DeviceText.NameOf(device, offer?.Candidate);
        string installed = device.Driver is { } driver ? driver.Version ?? "?" : Strings.Get("Row_None");
        string? hardwareId = group == ResultGroup.NoDriverFound && device.HardwareIds.Count > 0 ? device.HardwareIds[0] : null;
        string text = own ?? hardwareId ?? "";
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
        else if (section == ResultSection.Optional)
        {
            // WHY another text then: with the switch in Settings on it is ticked like the others, and only the risk is left to say.
            text = Strings.Get(ResultSections.SelectedByDefault(section, settings) ? "Row_ManualOnlyWhy" : "Row_ManualOnly");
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

        // WHY none for an add-on: the driver stays, and next to its version the add-on's date would look like the driver's.
        string dates = addons is null ? DeviceText.Dates(device.Driver?.Date, offer?.Candidate.Date) : "";
        var row = new DeviceRow
        {
            Name = name,
            Versions = offer is null && device.Driver is null ? "" : offer is null || addons is not null ? installed : $"{installed} -> {offer.Candidate.Version}",
            Source = offer is null ? dates : Join(" | ", dates, offer.Candidate.Source, DeviceText.Size(offer.Candidate.SizeBytes)),
            Text = text,
            Note = note,
            Details = DetailsOf(device, offer, section, result.Error),
            IsSelectable = selectable,
            Section = section,
            IgnoreRule = ignoreRule,
            HardwareId = hardwareId,
            Check = offer is null ? null : result.Check,
        };

        // WHY a failed one is not ticked again: the next run would most likely end the same way for it.
        row._isSelected = selectable && (keepSelection is not null && keepSelection.TryGetValue(device.InstanceId, out bool kept)
            ? kept
            : failed is null && ResultSections.SelectedByDefault(section, settings));
        return row;
    }

    private static string DetailsOf(Device device, DriverOffer? offer, ResultSection section, string? error)
    {
        var lines = new List<string>();
        if (section == ResultSection.Optional)
        {
            lines.Add(Strings.Get("Row_ManualOnlyWhy"));
        }

        lines.Add($"{Strings.Get("Details_Device")}: {device.InstanceId}");
        lines.Add($"{Strings.Get("Details_Class")}: {device.ClassDescription ?? device.ClassName ?? "?"}");
        if (device.Driver is { } d)
        {
            lines.Add($"{Strings.Get("Details_Installed")}: {Join(", ", d.Version, DeviceText.Date(d.Date), d.Provider, d.InfPath, d.MatchingDeviceId)}");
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

/// <summary>One group of the result list with its title.</summary>
/// <param name="title">The group's title.</param>
/// <param name="note">A sentence under the title. Empty for none.</param>
/// <param name="rows">The rows, in display order.</param>
/// <param name="folded">Starts folded: it needs no action.</param>
public sealed partial class ResultListGroup(string title, string note, IReadOnlyList<ResultRow> rows, bool folded)
{
    public string Title { get; } = title;

    public string Count => rows.Count.ToString(CultureInfo.CurrentCulture);

    public string Note { get; } = note;

    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    internal IReadOnlyList<ResultRow> Rows => rows;

    /// <summary>The rows when the group is open, else none. WHY two lists: only a folded group has a frame around its rows.</summary>
    public IReadOnlyList<ResultRow> OpenRows => folded ? [] : rows;

    public IReadOnlyList<ResultRow> FoldedRows => folded ? rows : [];

    public Visibility OpenVisibility => folded ? Visibility.Collapsed : Visibility.Visible;

    public Visibility FoldedVisibility => folded ? Visibility.Visible : Visibility.Collapsed;

    internal string Signature => Title + "\n" + string.Join('\n', rows.Select(r => r.Signature));
}
