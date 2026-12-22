using Dydus.Core.Gpu;

namespace Dydus.Core.Tests.Gpu;

public sealed class VisualCppVersionTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("v14.29.30153.00", true)]
    [InlineData("v14.38.33134.99", true)]
    [InlineData("v14.38.33135.00", false)]
    [InlineData("14.38.33135", false)]
    [InlineData("v14.52.37029.00", false)]
    public void OnlyAMissingOrOlderRuntime_IsInstalled(string? installed, bool needed) =>
        Assert.Equal(needed, VisualCppVersion.IsNeeded(VisualCppVersion.Parse(installed), new Version(14, 38, 33135, 0)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v")]
    [InlineData("14")]
    [InlineData("v14.x")]
    public void Parse_AnythingElse_IsNull(string? text) => Assert.Null(VisualCppVersion.Parse(text));
}
