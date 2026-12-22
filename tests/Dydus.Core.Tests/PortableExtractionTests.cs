using Dydus.Core;

namespace Dydus.Core.Tests;

public sealed class PortableExtractionTests
{
    [Theory]
    [InlineData("Dydus", true)]
    [InlineData("dydus", true)]
    [InlineData("Dydus-0.1.0-portable", true)]
    [InlineData("Dydus-1.2.3-beta.1-portable", true)]
    [InlineData("my-copy", false)]
    [InlineData("setup", false)]
    [InlineData("Dydus-portable", false)]
    [InlineData("Dydus-0.1.0", false)]
    [InlineData("DriverLift", false)]
    [InlineData("Dydus-0.1.0-setup", false)]
    public void IsAppFolder_OnlyDydusNames(string name, bool expected) =>
        Assert.Equal(expected, PortableExtraction.IsAppFolder(name));
}
