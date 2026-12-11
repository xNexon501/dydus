namespace Dydus.Windows.Tests;

public class ShellUserTests
{
    [Fact]
    public void RunForChosenFile_ReturnsTheResult() =>
        Assert.Equal(42, ShellUser.RunForChosenFile(() => 42));

    [Fact]
    public void RunForChosenFile_PassesTheWorksOwnErrorsOn() =>
        Assert.Throws<IOException>(() => ShellUser.RunForChosenFile(() => throw new IOException("disk full")));
}
