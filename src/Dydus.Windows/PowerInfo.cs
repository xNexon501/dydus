using System.Runtime.InteropServices;
using Dydus.Core;
using global::Windows.Win32;
using global::Windows.Win32.System.Power;

namespace Dydus.Windows;

public static class PowerInfo
{
    /// <summary>Whether a run should wait for the charger, and the charge in percent (null when Windows can't say).</summary>
    public static (BatteryAdvice Advice, int? Percent) Battery()
    {
        if (!PInvoke.GetSystemPowerStatus(out var status))
        {
            return (BatteryAdvice.None, null);
        }

        return (BatteryRule.Advise(status.ACLineStatus, status.BatteryFlag, status.BatteryLifePercent), status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : null);
    }

    /// <summary>
    /// Whether this PC looks like a laptop: it has a lid switch, or a battery that isn't a UPS. WHY not
    /// <c>GetSystemPowerStatus</c>: its battery flag doesn't tell a laptop battery from a UPS on a desktop, while
    /// <c>SYSTEM_POWER_CAPABILITIES</c> marks UPS batteries as short-term. False when Windows can't say.
    /// </summary>
    public static bool IsLaptop() => ReadIsLaptop() ?? false;

    /// <summary>Like <see cref="IsLaptop"/>, but null when Windows can't say.</summary>
    public static unsafe bool? ReadIsLaptop()
    {
        SYSTEM_POWER_CAPABILITIES caps = default;
        var status = PInvoke.CallNtPowerInformation(
            POWER_INFORMATION_LEVEL.SystemPowerCapabilities,
            default,
            new Span<byte>(&caps, Marshal.SizeOf<SYSTEM_POWER_CAPABILITIES>()));
        if (status.Value != 0)
        {
            return null;
        }

        return caps.LidPresent || (caps.SystemBatteriesPresent && !caps.BatteriesAreShortTerm);
    }
}
