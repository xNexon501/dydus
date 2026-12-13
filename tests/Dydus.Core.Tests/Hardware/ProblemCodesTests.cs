using System.Reflection;
using Dydus.Core.Hardware;

namespace Dydus.Core.Tests.Hardware;

public class ProblemCodesTests
{
    [Theory]
    [InlineData(22u, "Code 22: device is disabled")]
    [InlineData(28u, "Code 28: drivers are not installed")]
    [InlineData(43u, "Code 43: device reported a problem")]
    public void Describe_KnownCode(uint code, string expected)
    {
        Assert.Equal(expected, ProblemCodes.Describe(code));
    }

    [Fact]
    public void Describe_UnknownCode_ShowsNumberOnly()
    {
        Assert.Equal("Code 999", ProblemCodes.Describe(999));
    }

    [Theory]
    [InlineData(28u, true)]
    [InlineData(10u, true)]
    [InlineData(52u, true)]
    [InlineData(22u, false)]
    [InlineData(43u, false)]
    [InlineData(45u, false)]
    [InlineData(null, false)]
    public void IsDriverProblem_OnlyCodesFixedByADriver(uint? code, bool expected)
    {
        Assert.Equal(expected, ProblemCodes.IsDriverProblem(code));
    }

    [Fact]
    public void Descriptions_UseOnlyAscii()
    {
        // Project rule: no em-dash or en-dash in anything the user sees. ASCII-only covers both.
        var field = typeof(ProblemCodes).GetField("_descriptions", BindingFlags.NonPublic | BindingFlags.Static)!;
        var descriptions = (Dictionary<uint, string>)field.GetValue(null)!;

        Assert.NotEmpty(descriptions);
        Assert.All(descriptions.Values, text => Assert.True(text.All(char.IsAscii), text));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(ProblemCodes.Disabled, false)]
    [InlineData(ProblemCodes.RestartRequired, false)]
    [InlineData(ProblemCodes.NeedClassConfig, false)]
    [InlineData(10u, true)]
    [InlineData(43u, true)]
    public void MeansNotWorking_NotForAChoiceOrAPassingState(uint? code, bool expected) =>
        Assert.Equal(expected, ProblemCodes.MeansNotWorking(code));
}
