using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Hardware;

public class WindowsVersionTests
{
    [Theory]
    [InlineData(19045, null, "Windows 10")]
    [InlineData(21999, "Windows 10 Pro", "Windows 10")]
    [InlineData(22000, null, "Windows 11")]
    [InlineData(26300, "Windows 10 Pro", "Windows 11")] // what the registry of Windows 11 says
    [InlineData(26300, "Windows Server 2025 Standard", "Windows 11")]
    [InlineData(31000, "Windows 12 Home", "Windows 12")]
    public void Name(int build, string? productName, string expected)
    {
        Assert.Equal(expected, WindowsVersion.Name(build, productName));
    }

    [Fact]
    public void TargetPlatform_TakesTheReleaseAndTheNameFromTheSystem()
    {
        var system = new SystemInfo { OsVersion = "10.0.31000", OsBuild = 31000, OsDisplayVersion = "31H2", OsProductName = "Windows 12 Pro", Architecture = "X64" };

        var platform = TargetPlatform.FromSystemInfo(system)!;

        Assert.Equal(("31H2", 12), (platform.Release, platform.WindowsNumber));
        Assert.Equal(11, new TargetPlatform("amd64", 10, 0, 26300).WindowsNumber);
        Assert.Equal(10, new TargetPlatform("amd64", 10, 0, 19045).WindowsNumber);
    }
}
