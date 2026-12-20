namespace Dydus.Core;

public enum BatteryAdvice
{
    /// <summary>On the charger, no battery, or Windows can't say.</summary>
    None,

    /// <summary>On battery: the question asks to plug in the charger.</summary>
    OnBattery,

    /// <summary>On battery with <see cref="BatteryRule.MinPercent"/> or less: no download or install until the charger is in.</summary>
    TooLow,
}

/// <summary>
/// Whether a run should wait for the charger. WHY: a laptop that turns off in the middle of a driver install can be left
/// without a working driver.
/// </summary>
public static class BatteryRule
{
    /// <summary>The charge at which a run is refused on battery, as TinyNvidiaUpdateChecker does.</summary>
    public const int MinPercent = 15;

    /// <param name="acLine">0 on battery, 1 on the charger, 255 unknown (<c>SYSTEM_POWER_STATUS.ACLineStatus</c>).</param>
    /// <param name="flag">128 means no battery, 255 unknown (<c>BatteryFlag</c>).</param>
    /// <param name="percent">0 to 100, 255 unknown (<c>BatteryLifePercent</c>).</param>
    public static BatteryAdvice Advise(byte acLine, byte flag, byte percent) =>
        acLine != 0 || flag is 128 or 255
            ? BatteryAdvice.None
            : percent <= MinPercent ? BatteryAdvice.TooLow : BatteryAdvice.OnBattery;
}
