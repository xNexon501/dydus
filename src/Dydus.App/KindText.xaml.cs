using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The quiet line under a driver's name: what the device is, who made the driver, and at most one thing more.</summary>
public sealed record KindLine(string First, string Second = "", string Third = "")
{
    public static KindLine Empty { get; } = new("");

    public Visibility Visibility => First.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The parts that say something, in this order.</summary>
    internal static KindLine Of(params string?[] parts)
    {
        var said = parts.Where(p => !string.IsNullOrEmpty(p)).ToList();
        return new KindLine(said.ElementAtOrDefault(0) ?? "", said.ElementAtOrDefault(1) ?? "", said.ElementAtOrDefault(2) ?? "");
    }

    /// <summary>"Network adapter", "MediaTek"; the kind is left out when it is not known.</summary>
    internal static KindLine Of(DeviceKind kind, string? provider, string? more = null) =>
        Of(kind == DeviceKind.Other ? null : DeviceText.KindName(kind, null), PackageNames.ShortMaker(provider), more);
}

/// <summary>Shows a <see cref="KindLine"/>.</summary>
public sealed partial class KindText : UserControl
{
    private const string Gap = "   |   ";

    public KindText() => InitializeComponent();

    public KindLine Line
    {
        get;
        set
        {
            field = value;
            First.Text = value.First;
            SecondGap.Text = value.Second.Length > 0 ? Gap : "";
            Second.Text = value.Second;
            ThirdGap.Text = value.Third.Length > 0 ? Gap : "";
            Third.Text = value.Third;
        }
    } = KindLine.Empty;
}

/// <summary>A sign for each kind of device. WHY these: Windows 10's icon font has them too.</summary>
internal static class KindIcons
{
    public static string Of(DeviceKind kind) => kind switch
    {
        DeviceKind.Network => "\uE839",
        DeviceKind.Bluetooth => "\uE702",
        DeviceKind.Graphics => "\uF211",
        DeviceKind.Audio => "\uE767",
        DeviceKind.Storage => "\uEDA2",
        DeviceKind.Usb => "\uE88E",
        DeviceKind.System => "\uE950",
        DeviceKind.Camera => "\uE722",
        DeviceKind.Scanner => "\uE8FE",
        DeviceKind.Input => "\uE962",
        DeviceKind.Monitor => "\uE7F4",
        DeviceKind.Biometric => "\uE928",
        DeviceKind.Firmware => "\uE9F5",
        DeviceKind.Processor => "\uE964",
        DeviceKind.Ports => "\uECF0",
        DeviceKind.Component or DeviceKind.Extension => "\uEA86",
        _ => "\uE772",
    };
}
