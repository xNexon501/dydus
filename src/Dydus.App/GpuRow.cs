using System.ComponentModel;
using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Engine;
using Dydus.Sources;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>
/// One graphics card on the Graphics card tab, laid out like a row of the results: what its state is, the versions, the
/// install button, and below them the choice of the driver version. WHY it changes instead of being replaced: the list
/// the user just picked from must keep its place and the keyboard focus while the card is checked again.
/// </summary>
public sealed partial class GpuRow : INotifyPropertyChanged
{
    private GpuRow(GpuCheck check)
    {
        Check = check;
        Channels = check.Gpu.Vendor switch
        {
            GpuVendor.Nvidia => [GpuChannel.GameReady, GpuChannel.Studio],
            GpuVendor.Amd => [GpuChannel.Recommended, GpuChannel.Optional],
            _ => [],
        };
        ChannelNames = [.. Channels.Select(ChannelName)];
        OptionGroups = GpuOptionGroup.For(check.Gpu.Vendor);
        ShowOptions();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal GpuCheck Check { get; private set; }

    /// <summary>The channels the user can pick for this card's vendor; empty when the vendor has only one.</summary>
    internal IReadOnlyList<GpuChannel> Channels { get; }

    /// <summary>The card is being checked on another channel; <see cref="Check"/> has no result yet.</summary>
    public bool IsChecking { get; private set; }

    public Visibility CheckingVisibility => Show(IsChecking);

    public Visibility IconVisibility => Show(!IsChecking);

    public Style Icon => (Style)Application.Current.Resources[IconOf(Check)];

    public string Name => GpuUpdateRule.HasNoVendorDriver(Check.Gpu.Device) || Check.Gpu.Device.DisplayName == VendorName(Check.Gpu.Vendor)
        ? CardName(Check.Gpu)
        : Check.Gpu.Device.DisplayName;

    public IReadOnlyList<FaultRow> Faults => !IsChecking && Check.Failure is { Technical.Length: > 0 } failure ? [new FaultRow("", "", failure.Technical)] : [];

    public string Text => IsChecking ? Strings.Get($"Gpu_Channel{Check.Channel}_Checking") : StateText(Check);

    public string Versions => VersionsOf(Check);

    public string Source => SourceOf(Check);

    public Visibility SourceVisibility => Show(Source.Length > 0);

    public Visibility InstallVisibility => Show(Check.HasUpdate && !IsChecking);

    /// <summary>The way to the previous driver, for a card whose newest driver doesn't work.</summary>
    public Visibility HistoryVisibility => Show(!IsChecking && IsProblem(Check));

    public IReadOnlyList<string> ChannelNames { get; }

    // WHY -1 without channels (Intel): an index into an empty list is out of range for the ComboBox.
    public int ChannelIndex => Check.Channel is { } channel ? Channels.ToList().IndexOf(channel) : -1;

    /// <summary>One sentence on what the chosen channel is.</summary>
    public string ChannelNote => Check.Channel is { } channel && Channels.Contains(channel) ? Strings.Get($"Gpu_Channel{channel}_What") : "";

    public Visibility ChannelVisibility => Show(HasChannelChoice(Check));

    // WHY https only: the address comes from the vendor's answer and ends up in the user's browser.
    public Uri? ReleaseNotes => Check.HasUpdate && Check.Offer!.ReleaseNotesUrl is { Scheme: "https" } notes ? notes : null;

    public Visibility ReleaseNotesVisibility => Show(ReleaseNotes is not null);

    /// <summary>Intel: no source has a driver for the card, so the user may want Intel's own page.</summary>
    public Uri? IntelPage => GpuChecker.PointsToIntel(Check) ? GpuChecker.IntelDriverPage : null;

    public Visibility IntelPageVisibility => Show(IntelPage is not null);

    /// <summary>The link that hides the card's drivers in Windows Update, or shows them there again; empty before a scan of the whole PC.</summary>
    public string WindowsUpdateText => WindowsUpdateList.ButtonText(Check.Gpu.Device.InstanceId);

    public string WindowsUpdateTip => WindowsUpdateList.ButtonTip(Check.Gpu.Device.InstanceId);

    /// <summary>The mark in Windows Update changed.</summary>
    internal void WindowsUpdateChanged()
    {
        foreach (string name in (string[])[nameof(WindowsUpdateText), nameof(WindowsUpdateTip), nameof(FooterVisibility)])
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>"Advanced options", in groups; empty for Intel.</summary>
    public IReadOnlyList<GpuOptionGroup> OptionGroups { get; }

    public Visibility OptionsVisibility => Show(OptionGroups.Count > 0 && (Check.HasUpdate || RunsVendorDriver) && !IsChecking);

    /// <summary>What an install brings and leaves out. WHY only with a driver to install: nobody knows what the current one came with.</summary>
    public Visibility InstallPartsVisibility => Show(Check.HasUpdate);

    /// <summary>"Apply": only on the maker's own driver, the options are parts and settings of that one.</summary>
    public Visibility ApplyVisibility => Show(RunsVendorDriver);

    public bool CanApply => RunsVendorDriver && !RestartFirst && !IsReadingOptions;

    /// <summary>Windows is being read for what "Apply" has to change.</summary>
    public bool IsReadingOptions { get; private set; }

    /// <summary>WHY not while Windows is being read: a tick made then would not be in the question that follows.</summary>
    public bool CanTick => !IsReadingOptions;

    public string ApplyNote => RestartFirst ? Strings.Get("Options_RestartFirst") : _applyResult ?? Strings.Get("Options_ApplyNote");

    /// <summary>A driver of this card's maker waits for a restart of Windows.</summary>
    internal bool RestartFirst { get; private set; }

    private bool RunsVendorDriver => OptionGroups.Count > 0 && GpuUpdateRule.RunsVendorDriver(Check.Gpu);

    /// <summary>What came of the last click on "Apply" when nothing was changed; gone with the next tick.</summary>
    private string? _applyResult;

    public string OptionsLeftOut => OptionGroups.Count > 0 ? Strings.Get($"Options_LeftOut_{Check.Gpu.Vendor}") : "";

    public Visibility FooterVisibility => Show(HasChannelChoice(Check) || ReleaseNotes is not null || IntelPage is not null || WindowsUpdateText.Length > 0);

    internal static GpuRow From(GpuCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return new GpuRow(check);
    }

    /// <summary>What Windows had at the last read, per option; empty when it was not read for this card's driver.</summary>
    private IReadOnlyDictionary<GpuOption, GpuOptionStatus> _states = new Dictionary<GpuOption, GpuOptionStatus>();

    /// <summary>The card whose state <see cref="_states"/> is. WHY: a new driver, or another card in the same row, makes it stale.</summary>
    private Device? _statesOf;

    /// <summary>
    /// Whether the ticks can show what Windows has: only on the maker's own driver, the options belong to it. WHY not before a
    /// due restart: a part the new driver has not brought yet would count as disabled, and the next install would leave it out.
    /// </summary>
    internal bool CanReadStates => RunsVendorDriver && !IsChecking && !RestartFirst;

    /// <summary>Keeps what Windows has, and shows the ticks with it.</summary>
    internal void ShowStates(IReadOnlyList<GpuOptionStatus> states)
    {
        _states = states.ToDictionary(s => s.Option);
        _statesOf = Check.Gpu.Device;
        ShowOptions();
    }

    /// <summary>Shows the saved ticks.</summary>
    internal void ShowOptions()
    {
        if (_statesOf is not null && (!string.Equals(_statesOf.InstanceId, Check.Gpu.Device.InstanceId, StringComparison.OrdinalIgnoreCase) || _statesOf.Driver != Check.Gpu.Device.Driver))
        {
            (_states, _statesOf) = (new Dictionary<GpuOption, GpuOptionStatus>(), null);
        }

        foreach (var option in OptionGroups.SelectMany(g => g.Options))
        {
            option.Show(AppConfig.Settings, Check.HasUpdate, _states.GetValueOrDefault(option.Option));
        }

        // WHY the reading stays: a tick or a new check doesn't end it.
        ShowApply(IsReadingOptions, result: null);
    }

    internal void ShowApply(bool reading, string? result)
    {
        (IsReadingOptions, _applyResult) = (reading, result);
        foreach (string name in (string[])[nameof(IsReadingOptions), nameof(CanTick), nameof(CanApply), nameof(ApplyNote)])
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    /// <summary>Shows the same card's new check.</summary>
    internal void Update(GpuCheck check, bool isChecking, bool restartFirst)
    {
        ArgumentNullException.ThrowIfNull(check);
        Check = check;
        IsChecking = isChecking;
        RestartFirst = restartFirst;
        ShowOptions();

        // An empty name: every property.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
    }

    /// <summary>
    /// The user can pick the card's channel. WHY not with another provider's driver (a laptop maker's): DYDUŚ leaves it
    /// alone on every channel, so the choice would change nothing.
    /// </summary>
    internal static bool HasChannelChoice(GpuCheck check) =>
        check.Gpu.Vendor is GpuVendor.Nvidia or GpuVendor.Amd && check.State != GpuUpdateState.NoVendorDriver;

    internal static string ChannelName(GpuChannel channel) => Strings.Get($"Gpu_Channel{channel}");

    internal static string VendorName(GpuVendor vendor) => vendor switch
    {
        GpuVendor.Nvidia => "NVIDIA",
        GpuVendor.Amd => "AMD",
        _ => "Intel",
    };

    /// <summary>
    /// What to call the card on the other tabs. WHY not its own name without its maker's driver: Windows then names it
    /// after its basic driver ("Microsoft Basic Display Adapter").
    /// </summary>
    internal static string CardName(GpuDevice gpu) =>
        GpuUpdateRule.HasNoVendorDriver(gpu.Device) || gpu.Device.DisplayName == VendorName(gpu.Vendor)
            ? Strings.Format("Card_Nameless", VendorName(gpu.Vendor))
            : Strings.Format("Card_Name", gpu.Device.DisplayName);

    /// <summary>The same for a row that says under the name that it is a graphics card.</summary>
    internal static string NameInList(GpuDevice gpu) =>
        GpuUpdateRule.HasNoVendorDriver(gpu.Device) ? CardName(gpu) : gpu.Device.DisplayName;

    /// <summary>
    /// The installed driver's version as the card's maker writes it (NVIDIA 621.47, AMD 26.11.2), "none" for Windows'
    /// basic driver. WHY: next to the offered version, Windows' own number (32.0.x) looks like the newer one.
    /// </summary>
    internal static string VersionOf(GpuCheck check) =>
        GpuUpdateRule.HasNoVendorDriver(check.Gpu.Device) ? Strings.Get("Row_None")
        : check.AmdVersion is not { } amd ? VersionOf(check.Gpu.Device)
        : IsSameAmdVersion(check) ? AmdRelease.WithBuild(amd, check.AmdReleaseVersion)
        : amd;

    /// <summary>The installed driver's version as NVIDIA writes it, Windows' version for the others.</summary>
    internal static string VersionOf(Device device) => device.Driver is not { } driver ? Strings.Get("Row_None") : VersionOf(driver.Version, driver.Provider);

    internal static string VersionOf(string? version, string? provider) =>
        provider?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true
        && DriverVersion.TryParse(version, out var windows)
        && NvidiaVersion.FromDriverVersion(windows) is { } release
            ? release.ToString()
            : version ?? "?";

    /// <summary>"621.40 -> 621.47", or only the installed version when there is nothing to install.</summary>
    internal static string VersionsOf(GpuCheck check) =>
        VersionPair(check) is var (old, @new) && @new.Length > 0 ? $"{old} -> {@new}" : old;

    /// <summary>The installed version, and the offered one when there is something to install (else empty).</summary>
    internal static (string Old, string New) VersionPair(GpuCheck check) =>
        (VersionOf(check), check is { HasUpdate: true, Offer: { } offer } ? IsSameAmdVersion(check) ? AmdRelease.WithBuild(offer.Version, offer.InternalBuild) : offer.Version : "");

    /// <summary>A newer AMD build under the version that is installed already: without the builds it would read "26.11.2 -> 26.11.2".</summary>
    private static bool IsSameAmdVersion(GpuCheck check) => check.HasUpdate && check.AmdVersion == check.Offer!.Version;

    /// <summary>Under the versions: whose driver waits and its size, or whose driver is installed and its date.</summary>
    internal static string SourceOf(GpuCheck check)
    {
        if (check.HasUpdate)
        {
            return Join(VendorName(check.Offer!.Vendor), DeviceText.Size(check.Offer.SizeBytes));
        }

        return !GpuUpdateRule.HasNoVendorDriver(check.Gpu.Device) && check.Gpu.Device.Driver is { } driver
            ? Join(MakerOf(driver), DeviceText.Date(driver.Date))
            : "";
    }

    /// <summary>Windows reports that the card does not work.</summary>
    internal static bool HasProblem(Device device) => ProblemCodes.MeansNotWorking(device.ProblemCode);

    internal static string Size(long? bytes) =>
        bytes is { } b ? Strings.Format("Gpu_SizeMb", (b / 1048576.0).ToString("0", CultureInfo.CurrentCulture)) : Strings.Get("Gpu_SizeUnknown");

    // WHY a problem wins over "up to date": a card that doesn't work is not fine, and the newest driver may be the reason.
    private static bool IsProblem(GpuCheck check) => check.State == GpuUpdateState.UpToDate && HasProblem(check.Gpu.Device);

    private static string IconOf(GpuCheck check) => check switch
    {
        { Error: not null } => check.Channel is null ? "RunIconUnchanged" : "RunIconFailed",
        { State: GpuUpdateState.NotInstalled } => "RunIconProblem",
        { State: GpuUpdateState.UpdateAvailable } => "RunIconCard",
        { State: GpuUpdateState.UpToDate } => IsProblem(check) ? "RunIconProblem" : "RunIconInstalled",
        _ => "RunIconUnchanged",
    };

    /// <summary>What the card's state is, in a sentence.</summary>
    internal static string StateText(GpuCheck check)
    {
        if (check.NotChecked)
        {
            return Strings.Get("Gpu_NotChecked");
        }

        if (check.Error is not null)
        {
            return check.Channel is null ? Strings.Get("Gpu_NotSupported")
                : SourceText.Answer(check.Failure ?? new SourceFailure(VendorName(check.Gpu.Vendor), SourceProblem.Own), check.MayHaveInternet);
        }

        if (check.LeftOut is not null)
        {
            return Strings.Get("Gpu_IntelLeftOut");
        }

        if (check.Offer is not { } offer)
        {
            return check.Gpu.Vendor == GpuVendor.Intel ? Strings.Get("Gpu_IntelNoOffer")
                : Strings.Format("Gpu_NoOffer", VendorName(check.Gpu.Vendor), check.Channel is { } channel ? ChannelName(channel) : "");
        }

        return check.State switch
        {
            GpuUpdateState.UpdateAvailable => Strings.Format("Gpu_UpdateAvailable", DeviceText.Date(offer.Date)),
            GpuUpdateState.UpToDate when IsProblem(check) => Strings.Format("Gpu_Problem", DeviceText.Problem(check.Gpu.Device)!),
            GpuUpdateState.UpToDate => Strings.Get("Gpu_UpToDate"),
            GpuUpdateState.NotInstalled => Strings.Get("Card_Missing"),
            GpuUpdateState.NoVendorDriver => Strings.Format("Gpu_NoVendorDriver", MakerOf(check.Gpu.Device.Driver)),
            GpuUpdateState.CardSpecificDriver => Strings.Format("Gpu_CardSpecific", offer.Version),
            GpuUpdateState.OtherCardInTheWay => Strings.Format(check.Gpu.Vendor == GpuVendor.Amd ? "Gpu_TwinInTheWay" : "Gpu_OtherCardInTheWay", offer.Version, check.InTheWay ?? "?"),
            GpuUpdateState.NotAnUpdateForThisCard => Strings.Format(
                "Gpu_NotForThisCard",
                check.EarlierAttempt!.Time.ToLocalTime().ToString("d", CultureInfo.CurrentCulture),
                offer.Version),
            _ => Strings.Format("Gpu_Unknown", offer.Version),
        };
    }

    private static string MakerOf(InstalledDriver? driver) => PackageNames.ShortMaker(driver?.Provider) ?? "?";

    private static string Join(params string[] parts) => string.Join(" | ", parts.Where(p => p.Length > 0));

    private static Visibility Show(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
}
