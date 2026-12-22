using System.ComponentModel;
using Dydus.Core.Gpu;
using Dydus.Core.History;
using Dydus.Core.Settings;
using Dydus.Engine;

namespace Dydus.App;

/// <summary>One tick under "Advanced options" of a graphics card.</summary>
public sealed partial class GpuOptionItem : INotifyPropertyChanged
{
    internal GpuOptionItem(GpuVendor vendor, GpuOption option)
    {
        Vendor = vendor;
        Option = option;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal GpuVendor Vendor { get; }

    internal GpuOption Option { get; }

    public string Name => Strings.Get($"Option_{Option}");

    public string What => IsAvailable || Option != GpuOption.PhysX ? Strings.Get($"Option_{Option}_What") : Strings.Format("Options_WithInstallOnly", Strings.Get($"Option_{Option}_What"));

    public bool IsChosen { get; private set; }

    /// <summary>
    /// False for a part that only a driver install brings, while it is not installed and the card has no driver waiting, and for
    /// an AMD Software that AMD's own setup installed.
    /// </summary>
    public bool IsAvailable { get; private set; } = true;

    /// <summary>
    /// Hidden until a read finds AMD's report window or that DYDUŚ took it away: only AMD's full installer brings it, so most
    /// PCs have nothing to disable there.
    /// </summary>
    public Microsoft.UI.Xaml.Visibility Visibility { get; private set; }

    /// <summary>A short line under what it does: how the tick relates to what Windows has. Empty when there is nothing to say.</summary>
    public string Note { get; private set; } = "";

    /// <summary>What a screen reader says after the name.</summary>
    public string Help => Note.Length > 0 ? $"{What} {Note}" : What;

    public Microsoft.UI.Xaml.Visibility NoteVisibility => Note.Length > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    /// <summary>
    /// Shows what the settings say. The settings hold what Windows has since the last read (<see cref="GpuRow.ShowStates"/>), so a
    /// tick that differs from the state was clicked since. WHY raised also when nothing changed: a click that could not be
    /// saved is taken back.
    /// </summary>
    /// <param name="state">What Windows had at the last read; null when it was not read (no maker's driver yet, or not yet).</param>
    internal void Show(AppSettings settings, bool canInstall, GpuOptionStatus? state)
    {
        // WHY also for AMD's own setup: the app is there, though it is no choice of the user's here (GpuOptionStates.AsChoice).
        IsChosen = settings.OptionsFor(Vendor).Contains(Option) || state?.Note == GpuOptionStateNote.MakersSetup;
        IsAvailable = Option != GpuOption.PhysX ? state?.Note != GpuOptionStateNote.MakersSetup : canInstall || state?.State == GpuOptionState.On;
        Note = NoteOf(state, IsChosen);
        Visibility = Option == GpuOption.BugReportToolOff && state is null ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;

        // An empty name: every property.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    }

    /// <summary>WHY "Changes after Apply" first: what the tick says is then not what Windows has, and that matters most.</summary>
    internal static string NoteOf(GpuOptionStatus? state, bool chosen) => state switch
    {
        null => "",
        { State: GpuOptionState.Unknown, Note: GpuOptionStateNote.NoAudioDevice } => Strings.Get("OptionNote_NoAudioDevice"),
        { State: GpuOptionState.Unknown } => Strings.Get("OptionNote_CannotRead"),
        { Note: GpuOptionStateNote.MakersSetup } => Strings.Get("OptionNote_MakersSetup"),
        { State: GpuOptionState.Off, Option: GpuOption.PhysX } when chosen => Strings.Get("OptionNote_WithDriver"),
        _ when chosen != (state.State == GpuOptionState.On) => Strings.Get("OptionNote_AfterApply"),
        { State: GpuOptionState.On, Note: GpuOptionStateNote.Installed } => Strings.Get("OptionNote_Installed"),
        { State: GpuOptionState.On, ByDydus: false, Note: GpuOptionStateNote.ServiceDisabled } => Strings.Get("OptionNote_ServiceDisabled"),
        { State: GpuOptionState.On, ByDydus: false } => Strings.Get("OptionNote_OutsideDydus"),
        { State: GpuOptionState.Other, Note: GpuOptionStateNote.OverlaysDisabledOtherWay } => Strings.Get("OptionNote_OverlaysOtherWay"),
        { State: GpuOptionState.Other } => Strings.Get("OptionNote_OtherValue"),
        _ => "",
    };
}

/// <summary>Options whose tick means the same, under a heading that says what it does.</summary>
public sealed class GpuOptionGroup
{
    private GpuOptionGroup(string name, GpuVendor vendor, IEnumerable<GpuOption> options)
    {
        Title = Strings.Get($"OptionGroup_{name}");
        Note = name == More ? "" : Strings.Get($"OptionGroup_{name}_Note");
        Options = [.. options.Select(o => new GpuOptionItem(vendor, o))];
        StoreApps = name == Add ? StoreAppItem.For(vendor) : [];
    }

    private const string More = "More";
    private const string Add = "Add";

    public string Title { get; }

    public string Note { get; }

    public IReadOnlyList<GpuOptionItem> Options { get; }

    /// <summary>What the user can add from the Microsoft Store, below the ticks.</summary>
    public IReadOnlyList<StoreAppItem> StoreApps { get; }

    /// <summary>The groups that have an option for <paramref name="vendor"/>'s cards.</summary>
    internal static IReadOnlyList<GpuOptionGroup> For(GpuVendor vendor) =>
        [.. GpuOptions.For(vendor).GroupBy(NameOf).Select(g => new GpuOptionGroup(g.Key, vendor, g))];

    private static string NameOf(GpuOption option) => option switch
    {
        GpuOption.PhysX or GpuOption.AmdSoftware => Add,
        GpuOption.DlssIndicator => More,
        _ => "Disable",
    };
}

/// <summary>The texts about an option that was applied or undone, in the run and in the history.</summary>
internal static class OptionText
{
    /// <summary>"Ansel disabled" once it is, "Disable Ansel" when that failed or was undone.</summary>
    public static string Name(HistoryEntry entry) =>
        GpuOptionRun.OptionOf(entry) is not { } option ? entry.Option!.Option

        // Every entry about PhysX is an uninstall: it goes in with a driver, which has its own entry.
        : option == GpuOption.PhysX ? Strings.Get("Option_PhysX_Uninstall")
        : option == GpuOption.AmdSoftware && HistoryRuns.IsRollback(entry) ? Strings.Get("Option_AmdSoftware_Uninstall")
        : entry.Result is InstallResult.Installed or InstallResult.RebootRequired ? Strings.Get($"Option_{option}_Done")
        : Strings.Get($"Option_{option}");

    /// <summary>How it ended. Empty for one that is done: the name says it.</summary>
    public static string Result(HistoryEntry entry, bool restartDue)
    {
        string restart = restartDue ? Strings.Get("Summary_RestartToFinish") : "";
        return entry.Result switch
        {
            InstallResult.Installed or InstallResult.RebootRequired => restart,
            InstallResult.RolledBack when GpuOptionRun.OptionOf(entry) is GpuOption.PhysX or GpuOption.AmdSoftware => $"{Strings.Get("Option_Applied")} {restart}".TrimEnd(),
            InstallResult.RolledBack => $"{Strings.Get("Option_Undone")} {restart}".TrimEnd(),
            _ => Strings.Get(HistoryRuns.IsRollback(entry) ? "Option_NotUndone" : "Option_Failed"),
        };
    }
}
