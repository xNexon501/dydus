using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Engine;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>One graphics card on the Graphics card tab: its driver, what its vendor offers, the channel choice.</summary>
public sealed class GpuRow
{
    private GpuRow(GpuCheck check, IReadOnlyList<GpuChannel> channels)
    {
        Check = check;
        Channels = channels;
        var device = check.Gpu.Device;
        Name = GpuUpdateRule.HasNoVendorDriver(device) ? Strings.Format("Gpu_NamelessCard", VendorName(check.Gpu.Vendor))
            : device.DisplayName == VendorName(check.Gpu.Vendor) ? CardName(check.Gpu)
            : device.DisplayName;
        Driver = device.Driver is { } driver
            ? Strings.Format("Gpu_Driver", VersionOf(device), DeviceText.Date(driver.Date), driver.Provider ?? "?")
            : Strings.Get("Gpu_NoDriver");
        State = StateText(check);
        ChannelNames = [.. channels.Select(ChannelName)];
        ChannelNote = check.Channel is { } shown && channels.Contains(shown) ? Strings.Get($"Gpu_Channel{shown}_What") : "";
        // WHY -1 without channels (Intel): an index into an empty list is out of range for the ComboBox.
        ChannelIndex = channels.Count > 0 && check.Channel is { } channel ? Math.Max(0, channels.ToList().IndexOf(channel)) : -1;
        // WHY https only: the address comes from the vendor's answer and ends up in the user's browser.
        ReleaseNotes = check.HasUpdate && check.Offer!.ReleaseNotesUrl is { Scheme: "https" } notes ? notes : null;
        IntelPage = GpuChecker.PointsToIntel(check) ? GpuChecker.IntelDriverPage : null;
    }

    internal GpuCheck Check { get; }

    /// <summary>The channels the user can pick for this card's vendor; empty when the vendor has no source.</summary>
    internal IReadOnlyList<GpuChannel> Channels { get; }

    public string Name { get; }

    public string Driver { get; }

    public string State { get; }

    public IReadOnlyList<string> ChannelNames { get; }

    public int ChannelIndex { get; }

    /// <summary>One sentence on what the chosen channel is.</summary>
    public string ChannelNote { get; }

    public Visibility ChannelVisibility => Channels.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility InstallVisibility => Check.HasUpdate ? Visibility.Visible : Visibility.Collapsed;

    public Uri? ReleaseNotes { get; }

    public Visibility ReleaseNotesVisibility => ReleaseNotes is null ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Intel: the catalog has no install for the card, so the user may want Intel's own page.</summary>
    public Uri? IntelPage { get; }

    public Visibility IntelPageVisibility => IntelPage is null ? Visibility.Collapsed : Visibility.Visible;

    internal static GpuRow From(GpuCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        IReadOnlyList<GpuChannel> channels = check.Gpu.Vendor switch
        {
            GpuVendor.Nvidia => [GpuChannel.GameReady, GpuChannel.Studio],
            GpuVendor.Amd => [GpuChannel.Recommended, GpuChannel.Optional],
            _ => [],
        };
        return new GpuRow(check, channels);
    }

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

    /// <summary>The installed driver's version as the card's maker writes it (NVIDIA: 621.47), Windows' version for the others.</summary>
    internal static string VersionOf(Device device) => device.Driver is not { } driver ? Strings.Get("Row_None") : VersionOf(driver.Version, driver.Provider);

    internal static string VersionOf(string? version, string? provider) =>
        provider?.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) == true
        && DriverVersion.TryParse(version, out var windows)
        && NvidiaVersion.FromDriverVersion(windows) is { } release
            ? release.ToString()
            : version ?? "?";

    /// <summary>Windows reports that the card does not work.</summary>
    internal static bool HasProblem(Device device) => ProblemCodes.MeansNotWorking(device.ProblemCode);

    internal static string Size(long? bytes) =>
        bytes is { } b ? Strings.Format("Gpu_SizeMb", (b / 1048576.0).ToString("0", CultureInfo.CurrentCulture)) : Strings.Get("Gpu_SizeUnknown");

    private static string StateText(GpuCheck check)
    {
        if (check.Error is not null)
        {
            // WHY without the reason: it is a technical English text; the check's log has it.
            return Strings.Get(check.Channel is null ? "Gpu_NotSupported" : "Gpu_CheckFailed");
        }

        string vendor = VendorName(check.Gpu.Vendor);
        string channel = check.Channel is { } c ? ChannelName(c) : "";
        bool intel = check.Gpu.Vendor == GpuVendor.Intel;
        if (check.Offer is not { } offer)
        {
            return intel ? Strings.Get("Gpu_IntelNoOffer") : Strings.Format("Gpu_NoOffer", vendor, channel);
        }

        string release = $"{offer.Name} ({offer.Date.ToString("d", CultureInfo.CurrentCulture)})";
        return check.State switch
        {
            GpuUpdateState.UpdateAvailable => Strings.Format("Gpu_UpdateAvailable", release, Size(offer.SizeBytes)),

            // WHY before "up to date": a card that doesn't work is not fine, and the newest driver may be the reason.
            GpuUpdateState.UpToDate when HasProblem(check.Gpu.Device) => Strings.Format("Gpu_Problem", DeviceText.Problem(check.Gpu.Device)!),

            // WHY its own text: the catalog is often behind Intel's site, so "up to date" would claim too much.
            GpuUpdateState.UpToDate when intel => Strings.Format("Gpu_IntelUpToDate", release),
            GpuUpdateState.UpToDate => Strings.Format("Gpu_UpToDate", channel, release),
            GpuUpdateState.NotInstalled => Strings.Format("Gpu_NotInstalled", vendor, release, Size(offer.SizeBytes)),
            GpuUpdateState.NoVendorDriver => Strings.Format("Gpu_NoVendorDriver", vendor, release, check.Gpu.Device.Driver?.Provider ?? "?"),
            GpuUpdateState.CardSpecificDriver => Strings.Format("Gpu_CardSpecific", release),
            GpuUpdateState.NotAnUpdateForThisCard => Strings.Format(
                "Gpu_NotForThisCard",
                check.EarlierAttempt!.Time.ToLocalTime().ToString("d", CultureInfo.CurrentCulture),
                offer.Name),
            _ => Strings.Format("Gpu_Unknown", release),
        };
    }
}
