using Dydus.Core.Background;

namespace Dydus.Core.Tests.Background;

public class NotifierPathTests
{
    [Theory]
    [InlineData(@"C:\Program Files\Dydus\", @"C:\Program Files\Dydus\dydus-notifier.exe")]
    [InlineData(@"C:\Program Files\Dydus", @"C:\Program Files\Dydus\dydus-notifier.exe")]
    [InlineData(@"D:\dydus-test\", @"D:\dydus-test\dydus-notifier.exe")]
    public void NextToTheProgram(string folder, string expected) =>
        Assert.Equal(expected, BackgroundCommands.NotifierPathFor(folder));

    [Theory]
    [InlineData(@"C:\Program Files\Dydus\cli\")]
    [InlineData(@"C:\Program Files\Dydus\cli")]
    [InlineData(@"C:\Program Files\Dydus\CLI\")]
    public void InstalledCli_OneFolderUp(string folder) =>
        Assert.Equal(@"C:\Program Files\Dydus\dydus-notifier.exe", BackgroundCommands.NotifierPathFor(folder));

    [Theory]
    [InlineData(@"C:\cli\")]
    [InlineData(@"C:\cli")]
    public void CliFolderInADriveRoot_StaysFullyQualified(string folder) =>
        Assert.Equal(@"C:\dydus-notifier.exe", BackgroundCommands.NotifierPathFor(folder));

    [Theory]
    [InlineData(@"C:\Program Files\Dydus\client\", @"C:\Program Files\Dydus\client\dydus-notifier.exe")]
    [InlineData(@"C:\Program Files\Dydus\cli\x\", @"C:\Program Files\Dydus\cli\x\dydus-notifier.exe")]
    public void OnlyAFolderNamedCli_GoesUp(string folder, string expected) =>
        Assert.Equal(expected, BackgroundCommands.NotifierPathFor(folder));
}
