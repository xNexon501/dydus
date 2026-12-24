using Dydus.Core.Hardware;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>One device with a problem on the Tools tab, with a button for each fix it is offered.</summary>
public sealed class ProblemRow
{
    /// <param name="present">Every present device from the same scan (what sits below the device matters).</param>
    /// <param name="driverHint">What to try when the driver is the problem.</param>
    public ProblemRow(Device device, IReadOnlyCollection<Device> present, string driverHint)
    {
        ArgumentNullException.ThrowIfNull(device);
        Device = device;
        var fixes = DeviceFixes.For(device, present);
        string name = DeviceText.NameOf(device, offer: null).Name;
        Name = device.IsHidden ? Strings.Format("Tools_Hidden", name) : name;
        Details = string.Join("  |  ", new[] { device.ClassDescription ?? device.ClassName, device.InstanceId }.Where(s => !string.IsNullOrWhiteSpace(s)));
        Hint = device.ProblemCode == ProblemCodes.DisabledInFirmware ? Strings.Get("Tools_HintFirmware")
            : DeviceFixes.HasNoFix(device) ? Strings.Get("Tools_HintNoFix")
            : DeviceFixes.SuggestDriverCheck(device) ? driverHint
            : fixes.Contains(DeviceFix.RestartDevice) && !fixes.Contains(DeviceFix.ReinstallDriver) ? Strings.Get("Tools_HintNoReinstall")
            : string.Empty;
        EnableVisibility = Show(fixes, DeviceFix.Enable);
        RestartVisibility = Show(fixes, DeviceFix.RestartDevice);
        ReinstallVisibility = Show(fixes, DeviceFix.ReinstallDriver);
        RestartWindowsVisibility = Show(fixes, DeviceFix.RestartWindows);
    }

    public Device Device { get; }

    public string Name { get; }

    /// <summary>e.g. "The device cannot start (code 10)".</summary>
    public string Status => DeviceText.Problem(Device) ?? Device.StatusText;

    public string Details { get; }

    public string Hint { get; }

    public Visibility HintVisibility => Hint.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility EnableVisibility { get; }

    public Visibility RestartVisibility { get; }

    public Visibility ReinstallVisibility { get; }

    public Visibility RestartWindowsVisibility { get; }

    private static Visibility Show(IReadOnlyList<DeviceFix> fixes, DeviceFix fix) =>
        fixes.Contains(fix) ? Visibility.Visible : Visibility.Collapsed;
}
