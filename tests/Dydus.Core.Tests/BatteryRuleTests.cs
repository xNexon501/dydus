namespace Dydus.Core.Tests;

public class BatteryRuleTests
{
    [Theory]
    [InlineData(1, 8, 10, BatteryAdvice.None)]
    [InlineData(255, 1, 80, BatteryAdvice.None)]
    [InlineData(0, 128, 255, BatteryAdvice.None)]
    [InlineData(0, 255, 255, BatteryAdvice.None)]
    [InlineData(0, 1, 80, BatteryAdvice.OnBattery)]
    [InlineData(0, 2, 16, BatteryAdvice.OnBattery)]
    [InlineData(0, 2, 15, BatteryAdvice.TooLow)]
    [InlineData(0, 4, 3, BatteryAdvice.TooLow)]
    [InlineData(0, 2, 255, BatteryAdvice.OnBattery)]
    public void Advise(byte acLine, byte flag, byte percent, BatteryAdvice expected) =>
        Assert.Equal(expected, BatteryRule.Advise(acLine, flag, percent));
}
