using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Windows;

namespace Dydus.Engine.Tests;

/// <summary>The lines the CLI prints and the app's logs keep.</summary>
public class RunTextTests
{
    private static readonly Device _device = new() { InstanceId = @"PCI\A\1", FriendlyName = "Audio" };

    private static HistoryEntry Entry(InstallResult result, string? message, string? newVersion = "2.0.0.0") => new(
        "id",
        DateTimeOffset.UnixEpoch,
        @"PCI\A\1",
        "Audio",
        @"PCI\VEN_1",
        new HistoryDriver("1.0.0.0", null, null, "oem1.inf"),
        new HistoryDriver(newVersion, null, null, null),
        null,
        "Test",
        result,
        message,
        null);

    private static readonly StorePackage _package = new()
    {
        PublishedName = "oem8.inf",
        OriginalName = "mouse.inf",
        Inf = DriverInf.FromFile(InfFile.Parse("""
            [Version]
            Signature = "$WINDOWS NT$"
            Class     = Mouse
            Provider  = Contoso
            DriverVer = 01/15/2025,1.0.0.0
            """)),
        Size = 1000,
    };

    [Fact]
    public void Entry_FailureNamesTheReason() =>
        Assert.Equal("Audio: 1.0.0.0 -> 2.0.0.0  FAILED (signature check failed)", LogLines.Entry(Entry(InstallResult.Failed, "signature check failed")));

    [Fact]
    public void Entry_AddonNamesIt_AndNotTheUnchangedDriver()
    {
        var driver = new HistoryDriver("6.0.9700.1", null, "Realtek", "oem1.inf");
        var entry = new HistoryEntry("1", DateTimeOffset.UnixEpoch, "X", "Realtek Audio", "X", driver, driver, null, "Driver backup", InstallResult.KeptCurrent, null, null, "ext 1.0.0.0");

        Assert.Equal("Realtek Audio: add-on ext 1.0.0.0  not installed, the add-on is already there", LogLines.Entry(entry));
    }

    [Fact]
    public void Entry_RestartNeededAddsNoMessage() =>
        Assert.Equal("Audio: 1.0.0.0 -> (after restart)  installed, restart needed", LogLines.Entry(Entry(InstallResult.RebootRequired, Updater.RestartReason, newVersion: null)));

    [Theory]
    [InlineData("the driver is installed, but the NVIDIA installer ended with code 0x800705B4", "the driver is installed, but the NVIDIA installer ended with code 0x800705B4")]
    [InlineData("restart Windows to finish; the add-on ext.inf was not staged: damaged", "the add-on ext.inf was not staged: damaged")]
    [InlineData("restart Windows to finish", null)]
    [InlineData(null, null)]
    public void Message_RestartNeeded_KeepsAWarning(string? message, string? shown) =>
        Assert.Equal(shown, LogLines.Message(Entry(InstallResult.RebootRequired, message)));

    [Theory]
    [InlineData(InstallResult.Installed, "installed")]
    [InlineData(InstallResult.KeptCurrent, "not installed, the current driver stays")]
    [InlineData(InstallResult.RolledBack, "rolled back")]
    [InlineData(InstallResult.Failed, "FAILED")]
    public void Result_Words(InstallResult result, string text) => Assert.Equal(text, LogLines.Result(result));

    [Fact]
    public void Event_LinesForTheRunSteps()
    {
        Assert.Equal("[2/3] Downloading Audio...", LogLines.Event(new DownloadStarted(1, 3, _device)));
        Assert.Equal("[2/3] Installing Audio 2.0.0.0...", LogLines.Event(new InstallStarted(1, 3, _device, DriverVersion.ParseOrNull("2.0.0.0")!.Value)));
        Assert.Equal("[1] Microsoft Update Catalog is busy, waiting 91 s", LogLines.Event(new CatalogBusyWait(0, TimeSpan.FromSeconds(90.2))));
        Assert.Equal("Restore point #42 created", LogLines.Event(new RestorePointReady(new RestorePointHandle(42, CreatedHere: true))));
        Assert.Equal("[1] Audio: 1.0.0.0 -> 2.0.0.0  installed", LogLines.Event(new EntryRecorded(0, Entry(InstallResult.Installed, null))));
        Assert.Equal("Removing oem8.inf (mouse.inf)...", LogLines.Event(new PackageRemovalStarted(new CleanupCandidate(_package, CleanupReason.OlderVersion, null, []))));
    }

    [Fact]
    public void Event_DownloadFinishedNamesTheUrlSizeAndHashes()
    {
        var download = new PackageDownload(new Uri("https://catalog.s.download.windowsupdate.com/d/msdownload/a.cab"), "a.cab", new byte[32], new byte[20]);

        Assert.Equal(
            "[2] Downloaded https://catalog.s.download.windowsupdate.com/d/msdownload/a.cab (12.5 MB), SHA-256 and SHA-1 match",
            LogLines.Event(new DownloadFinished(1, download, 13_107_200)));
        Assert.Equal(
            "[1] Downloaded https://catalog.s.download.windowsupdate.com/d/msdownload/a.cab (2 KB), SHA-256 matches",
            LogLines.Event(new DownloadFinished(0, download with { Sha1 = null }, 1025)));
    }

    [Theory]
    [InlineData(0, "(0 bytes)")]
    [InlineData(1023, "(1023 bytes)")]
    [InlineData(1024, "(1 KB)")]
    public void Event_DownloadFinishedGivesASmallFileInBytes(long bytes, string size)
    {
        var download = new PackageDownload(new Uri("https://us.download.nvidia.com/a.exe"), "a.exe", null, null) { SignerOnly = true };

        Assert.Contains(size, LogLines.Event(new DownloadFinished(0, download, bytes)), StringComparison.Ordinal);
    }

    [Fact]
    public void Event_SharedDownloadSaysSo()
    {
        var download = new PackageDownload(new Uri("https://catalog.s.download.windowsupdate.com/a.cab"), "a.cab", new byte[32], null);

        Assert.StartsWith("[3] Same file as another driver of this run", LogLines.Event(new DownloadFinished(2, download, 10, Shared: true)), StringComparison.Ordinal);
    }

    [Fact]
    public void Event_DownloadFinishedWithoutAHashSaysTheSignatureDecides()
    {
        var download = new PackageDownload(new Uri("https://us.download.nvidia.com/a.exe"), "a.exe", null, null) { SignerOnly = true };

        Assert.EndsWith("no hash published by the source, so the signature is what decides", LogLines.Event(new DownloadFinished(0, download, 10)), StringComparison.Ordinal);
    }

    [Fact]
    public void Event_PackageVerifiedNamesTheFileAndSigner() =>
        Assert.Equal(
            "[3] Verified: rtwlane.inf is signed by Microsoft Windows Hardware Compatibility Publisher and fits the device",
            LogLines.Event(new PackageVerified(2, "rtwlane.inf", "Microsoft Windows Hardware Compatibility Publisher")));

    [Fact]
    public void Event_DownloadProgressHasNoLine() =>
        Assert.Null(LogLines.Event(new DownloadProgressed(0, new Sources.Download.DownloadProgress(10, 100))));

    [Theory]
    [InlineData(PackageRemovalResult.Removed, "oem8.inf (mouse.inf): removed")]
    [InlineData(PackageRemovalResult.InUse, "oem8.inf (mouse.inf): kept, a device still uses it (Mouse)")]
    [InlineData(PackageRemovalResult.Failed, "oem8.inf (mouse.inf): FAILED: Mouse")]
    public void Removal_Lines(PackageRemovalResult result, string text) =>
        Assert.Equal(text, LogLines.Removal(new PackageRemoval(new CleanupCandidate(_package, CleanupReason.OlderVersion, null, []), result, "Mouse")));

    [Fact]
    public void Fix_NamesTheProblemAndADriverChange()
    {
        var outcome = new DeviceFixOutcome(DeviceFixResult.StillProblem, _device with { Driver = new InstalledDriver { Provider = "Contoso", Version = "2.0", InfPath = @"C:\Windows\INF\oem9.inf" } }, "code 10")
        {
            DriverBefore = new InstalledDriver { Provider = "Contoso", Version = "1.0", InfPath = @"C:\Windows\INF\oem8.inf" },
        };

        Assert.Equal("Done, but the device still reports a problem: code 10", LogLines.Fix(outcome));
        Assert.Equal("Windows chose a different driver: Contoso 2.0 (oem9.inf) (before: Contoso 1.0 (oem8.inf)).", LogLines.FixDriverChange(outcome));
        Assert.Null(LogLines.FixDriverChange(outcome with { Device = null }));
    }

    [Theory]
    [InlineData(InstallResult.Installed, InstallResult.Installed, LogResult.Succeeded)]
    [InlineData(InstallResult.Installed, InstallResult.Failed, LogResult.Partly)]
    [InlineData(InstallResult.KeptCurrent, InstallResult.Failed, LogResult.Partly)]
    [InlineData(InstallResult.Failed, InstallResult.Failed, LogResult.Failed)]
    public void Outcome_ARunWithSomeFailures_IsPartly(InstallResult first, InstallResult second, LogResult expected)
    {
        static HistoryEntry Entry(InstallResult result) => new(
            "1", DateTimeOffset.UnixEpoch, "X", "X", "X", new HistoryDriver(null, null, null, null), new HistoryDriver("2.0", null, null, null), null, "Test", result, null, null);

        Assert.Equal(expected, LogLines.Outcome(new UpdateOutcome([Entry(first), Entry(second)], UpdateStop.Completed)).Result);
        Assert.Equal(LogResult.Cancelled, LogLines.Outcome(new UpdateOutcome([Entry(first), Entry(second)], UpdateStop.Cancelled)).Result);
    }
}
