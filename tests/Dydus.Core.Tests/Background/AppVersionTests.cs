using Dydus.Core.Background;

namespace Dydus.Core.Tests.Background;

public class AppVersionTests
{
    [Theory]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData(" V0.10.0 ", "0.10.0")]
    [InlineData("1.2.3-beta.1", "1.2.3-beta.1")]
    [InlineData("1.2.3+build.5", "1.2.3")]
    [InlineData("1.2.3-rc.1+abc", "1.2.3-rc.1")]
    public void Parse(string text, string expected) => Assert.Equal(expected, AppVersion.Parse(text)?.ToString());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("latest")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("01.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-beta..1")]
    [InlineData("1.2.3-beta.01")]
    [InlineData("1.2.3-bęta")]
    [InlineData("-1.2.3")]
    [InlineData("99999999999.0.0")]
    public void Parse_NotAVersion_IsNull(string? text) => Assert.Null(AppVersion.Parse(text));

    /// <summary>The order example from Semantic Versioning 2.0.0, item 11.4.</summary>
    [Fact]
    public void Precedence_FollowsSemVer()
    {
        string[] ordered =
        [
            "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2", "1.0.0-beta.11",
            "1.0.0-rc.1", "1.0.0", "1.0.1", "1.1.0", "2.0.0",
        ];

        for (int i = 1; i < ordered.Length; i++)
        {
            var lower = AppVersion.Parse(ordered[i - 1])!;
            var higher = AppVersion.Parse(ordered[i])!;
            Assert.True(higher.IsNewerThan(lower), $"{ordered[i]} > {ordered[i - 1]}");
            Assert.True(lower < higher);
            Assert.False(lower.IsNewerThan(higher));
        }
    }

    [Fact]
    public void Equal_IgnoresTheLeadingVAndBuildMetadata()
    {
        Assert.Equal(AppVersion.Parse("v1.2.3-rc.1"), AppVersion.Parse("1.2.3-rc.1+x"));
        Assert.False(AppVersion.Parse("1.2.3")!.IsNewerThan(AppVersion.Parse("v1.2.3")!));
    }

    [Fact]
    public void RunningVersion_Parses() => Assert.NotNull(AppVersion.Parse(ProductInfo.Version));
}
