using Dydus.Core.Hardware;
using Dydus.Core.History;

namespace Dydus.Engine.Tests;

public class InstallReasonsTests
{
    private static HistoryEntry Entry(string? message, InstallResult result = InstallResult.Failed) => new(
        "1", DateTimeOffset.UnixEpoch, "PCI\\X\\1", "X", "PCI\\X", new HistoryDriver("1.0", null, null, "oem1.inf"),
        new HistoryDriver("2.0", null, null, null), null, "Microsoft Update Catalog x", result, message, null);

    [Theory]
    [InlineData(null, InstallReason.None)]
    [InlineData(Updater.CancelledReason, InstallReason.Cancelled)]
    [InlineData(Updater.NoRestorePointReason, InstallReason.NoRestorePoint)]
    [InlineData("the download timed out", InstallReason.DownloadTimedOut)]
    [InlineData("Download failed: https://x/y.cab (No such host is known.)", InstallReason.DownloadFailed)]
    [InlineData("Microsoft Update Catalog request failed: https://x (No such host is known.)", InstallReason.DownloadFailed)]
    [InlineData("The Windows Update driver 1.2 is not in the Microsoft Update Catalog, so DYDUŚ can't download it.", InstallReason.NotInCatalog)]
    [InlineData("SHA-256 of https://x/y.cab does not match what the source published.", InstallReason.Damaged)]
    [InlineData("Not enough free disk space for y.cab: 700 MB needed, 20 MB free on the drive of C:\\x.", InstallReason.NoDiskSpace)]
    [InlineData("no INF in the package lists PCI\\X for this system", InstallReason.NotForDevice)]
    [InlineData("the package only has an add-on, not a driver, (extension INF) for PCI\\X", InstallReason.NotForDevice)]
    [InlineData("the package is not an update for this card's current driver, so this release is not offered again: the display driver: u0206915.inf leaves this device out (ExcludeID)", InstallReason.NotForDevice)]
    [InlineData("a.sys is not covered by x.cat: not signed", InstallReason.Signature)]
    [InlineData("x.inf names no catalog file, so it can't be signed", InstallReason.Signature)]
    [InlineData("the device is no longer present", InstallReason.DeviceGone)]
    [InlineData("backup failed, not installed: Access is denied.", InstallReason.BackupFailed)]
    [InlineData("not installed: the device is disabled, and the same package would also update Y. Enable the device first.", InstallReason.DeviceDisabled)]
    [InlineData("DiInstallDevice failed: The hash for the file is not present (0x800B0109)", InstallReason.Other)]
    public void Of_KnownMessages(string? message, InstallReason expected) => Assert.Equal(expected, InstallReasons.Of(Entry(message)));

    [Theory]
    [InlineData("Windows ranked the new driver as not better and kept the current one", InstallReason.WindowsKeptCurrent)]
    [InlineData("the package's driver 2.0 is not an update for this device (NotNewerVersion)", InstallReason.NotNewer)]
    [InlineData("the package's driver 2.0 is not an update for this device (LessSpecificMatch)", InstallReason.LessSpecific)]
    [InlineData(GpuUpdater.NotAnUpdatePrefix + "display driver: the package's driver 2.0 is not an update for this device (LessSpecificMatch)", InstallReason.LessSpecific)]
    [InlineData("x.inf is not an update for this device any more (UnsupportedOs)", InstallReason.NotForDevice)]
    [InlineData("x.inf is not an update for this device any more (OlderDate)", InstallReason.NotNewer)]
    [InlineData("HP's package has no driver of its own (INF) for this device; HP's setup installs it, and DYDUŚ doesn't run that", InstallReason.OnlySetup)]
    public void Of_KeptDrivers(string message, InstallReason expected) =>
        Assert.Equal(expected, InstallReasons.Of(Entry(message, InstallResult.KeptCurrent)));

    [Fact]
    public void Of_ASharedId_AsThePlannerWritesIt()
    {
        Assert.Equal(InstallReason.SharedId, InstallReasons.Of(Entry(SharedIds.Error(1, "PCI\\X"))));
    }

    [Fact]
    public void AProblemAfterTheInstall_HasItsCode()
    {
        var before = new Device { InstanceId = "A", Driver = new InstalledDriver { InfPath = "oem1.inf" } };
        string message = GpuUpdater.ProblemAfterInstall(before, before with { ProblemCode = 31 })!;

        foreach (string text in new[] { message, "its add-on x.inf was installed; " + message })
        {
            var entry = Entry(text, InstallResult.Installed);
            Assert.Equal(InstallReason.DeviceProblem, InstallReasons.Of(entry));
            Assert.Equal(31u, InstallReasons.ProblemCode(entry));
        }

        Assert.Null(InstallReasons.ProblemCode(Entry("the download timed out")));
    }

    [Fact]
    public void ARestartAlone_IsNoReason()
    {
        Assert.Equal(InstallReason.None, InstallReasons.Of(Entry(Updater.RestartReason, InstallResult.RebootRequired)));
    }
}
