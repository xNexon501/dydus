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

    public string What => IsAvailable ? Strings.Get($"Option_{Option}_What") : Strings.Format("Options_WithInstallOnly", Strings.Get($"Option_{Option}_What"));

    public bool IsChosen { get; private set; }

    /// <summary>False for a part that only a driver install brings, while the card has none waiting.</summary>
    public bool IsAvailable { get; private set; } = true;

    /// <summary>Shows what the settings say. WHY raised also when nothing changed: a click that could not be saved is taken back.</summary>
    internal void Show(AppSettings settings, bool canInstall)
    {
        IsChosen = settings.OptionsFor(Vendor).Contains(Option);
        IsAvailable = canInstall || Option != GpuOption.PhysX;

        // An empty name: every property.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    }
}

/// <summary>Options whose tick means the same, under a heading that says what it does.</summary>
public sealed class GpuOptionGroup
{
    private GpuOptionGroup(string name, GpuVendor vendor, IEnumerable<GpuOption> options)
    {
        Title = Strings.Get($"OptionGroup_{name}");
        Note = name == More ? "" : Strings.Get($"OptionGroup_{name}_Note");
        Options = [.. options.Select(o => new GpuOptionItem(vendor, o))];
    }

    private const string More = "More";

    public string Title { get; }

    public string Note { get; }

    public IReadOnlyList<GpuOptionItem> Options { get; }

    /// <summary>The groups that have an option for <paramref name="vendor"/>'s cards.</summary>
    internal static IReadOnlyList<GpuOptionGroup> For(GpuVendor vendor) =>
        [.. GpuOptions.For(vendor).GroupBy(NameOf).Select(g => new GpuOptionGroup(g.Key, vendor, g))];

    private static string NameOf(GpuOption option) => option switch
    {
        GpuOption.PhysX => "Add",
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
        : entry.Result is InstallResult.Installed or InstallResult.RebootRequired ? Strings.Get($"Option_{option}_Done")
        : Strings.Get($"Option_{option}");

    /// <summary>How it ended. Empty for one that is done: the name says it.</summary>
    public static string Result(HistoryEntry entry, bool restartDue)
    {
        string restart = restartDue ? Strings.Get("Summary_RestartToFinish") : "";
        return entry.Result switch
        {
            InstallResult.Installed or InstallResult.RebootRequired => restart,
            InstallResult.RolledBack => $"{Strings.Get("Option_Undone")} {restart}".TrimEnd(),
            _ => Strings.Get(HistoryRuns.IsRollback(entry) ? "Option_NotUndone" : "Option_Failed"),
        };
    }
}
