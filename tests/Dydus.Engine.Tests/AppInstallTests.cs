namespace Dydus.Engine.Tests;

public class AppInstallTests
{
    /// <summary>Setup keeps its log open while it works, for others to read. That tells a running one from one that gave up.</summary>
    [Fact]
    public void IsOpen_OnlyWhileSomebodyWritesTheFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to share an open file.");
        var folder = Directory.CreateTempSubdirectory("dydus-install-");
        try
        {
            var log = new FileInfo(Path.Combine(folder.FullName, "setup.log"));
            Assert.False(AppInstall.IsOpen(log));
            using (new FileStream(log.FullName, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            {
                Assert.True(AppInstall.IsOpen(log));
            }

            Assert.False(AppInstall.IsOpen(log));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
