using Dydus.Core.Drivers;
using Dydus.Core.Gpu;

namespace Dydus.Core.Tests.Gpu;

public class GpuVersionTests
{
    [Theory]
    [InlineData("621.40", 62140)]
    [InlineData("566.03", 56603)]
    public void Nvidia_TryParse(string text, int value)
    {
        Assert.True(NvidiaVersion.TryParse(text, out var version));
        Assert.Equal(value, version.Value);
        Assert.Equal(text, version.ToString());
    }

    [Theory]
    [InlineData("621.4")]
    [InlineData("62.140")]
    [InlineData("621,40")]
    [InlineData("+21.40")]
    [InlineData("32.0.15.6636")]
    [InlineData(null)]
    public void Nvidia_TryParse_RefusesOtherForms(string? text) =>
        Assert.False(NvidiaVersion.TryParse(text, out _));

    [Theory]
    [InlineData("32.0.15.6636", "566.36")]
    [InlineData("32.0.16.2140", "621.40")]
    [InlineData("31.0.15.145", "501.45")]
    public void Nvidia_FromDriverVersion(string driverVersion, string expected) =>
        Assert.Equal(expected, NvidiaVersion.FromDriverVersion(DriverVersion.ParseOrNull(driverVersion)!.Value).ToString());

    [Fact]
    public void Nvidia_FromDriverVersion_IsNullWhenTheLastPartIsTooLong() =>
        Assert.Null(NvidiaVersion.FromDriverVersion(new DriverVersion(32, 0, 15, 10000)));

    [Theory]
    [InlineData("25.10.45.29-261112a-206089C-AMD-Software-Adrenalin-Edition", "25.10.45.29")]
    [InlineData("26.20.29.02-261116a-206168C-AMD-Software-Adrenalin-Edition", "26.20.29.2")]
    [InlineData(" 23.19.27.04 ", "23.19.27.4")]
    public void Amd_BuildVersion(string text, string expected) =>
        Assert.Equal(expected, AmdRelease.BuildVersion(text).ToString());

    [Theory]
    [InlineData("21.09.02-210415a")]
    [InlineData("26.11.2")]
    [InlineData("AMD-Software")]
    [InlineData("")]
    [InlineData(null)]
    public void Amd_BuildVersion_IsNullWithoutFourNumbers(string? text) =>
        Assert.Null(AmdRelease.BuildVersion(text));

    [Theory]
    [InlineData("26.11.2", "26.11.2")]
    [InlineData(" 25.9.1 ", "25.9.1")]
    [InlineData("26.11.2 Beta", null)]
    [InlineData("26", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Amd_MarketingVersion_IsOnlyAVersion(string? text, string? expected) =>
        Assert.Equal(expected, AmdRelease.MarketingVersion(text));

    [Theory]
    [InlineData("25.10.45.29-261112a-206089C-AMD-Software-Adrenalin-Edition", "26.11.2 (25.10.45.29)")]
    [InlineData("AMD-Software", "26.11.2")]
    [InlineData(null, "26.11.2")]
    public void Amd_WithBuild(string? build, string expected) =>
        Assert.Equal(expected, AmdRelease.WithBuild("26.11.2", build));
}
