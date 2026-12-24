using Dydus.Core.Gpu;
using Dydus.Core.History;

namespace Dydus.Engine.Tests;

public class OldBackupsTests
{
    private static readonly HistoryDriver _none = new(null, null, null, null);

    private static HistoryEntry Update(string id, string from, string to, InstallResult result = InstallResult.Installed, string device = "PCI\\A\\1", string? backup = "") => new(
        id,
        DateTimeOffset.UnixEpoch,
        device,
        "Device",
        "PCI\\VEN_1",
        new HistoryDriver(from, null, null, "oem1.inf"),
        new HistoryDriver(to, null, null, null),
        backup == "" ? id : backup,
        "Test",
        result,
        null,
        null);

    private static HistoryEntry Option(string id, string option, InstallResult result = InstallResult.Installed, string? backup = "", string device = "PCI\\A\\1") =>
        Update(id, "1.0.0.0", "2.0.0.0", result, device, backup) with { Old = _none, New = _none, Option = new HistoryOption(option, []) };

    private static IReadOnlyList<string> Unused(params HistoryEntry[] entries) => OldBackups.Unused(new(InstallHistory.CurrentSchemaVersion, entries));

    [Fact]
    public void OnlyTheNewestChangeOfADeviceKeepsItsCopy() =>
        Assert.Equal(["1", "2"], Unused(Update("1", "1.0.0.0", "2.0.0.0"), Update("2", "2.0.0.0", "3.0.0.0"), Update("3", "3.0.0.0", "4.0.0.0"), Update("4", "1.0.0.0", "2.0.0.0", device: "PCI\\B\\1")));

    [Fact]
    public void AfterARollback_NothingIsLeftToGoBackTo() =>
        Assert.Equal(["1"], Unused(Update("1", "1.0.0.0", "2.0.0.0"), Update("2", "2.0.0.0", "1.0.0.0", InstallResult.RolledBack, backup: null)));

    [Fact]
    public void AFailedRollback_KeepsTheCopy() =>
        Assert.Empty(Unused(Update("1", "1.0.0.0", "2.0.0.0"), Update("2", "2.0.0.0", "1.0.0.0", InstallResult.Failed, backup: null)));

    [Fact]
    public void AnUpdateThatWaitsForARestart_KeepsItsCopy() =>
        Assert.Equal(["1"], Unused(Update("1", "1.0.0.0", "2.0.0.0"), Update("2", "2.0.0.0", "3.0.0.0", InstallResult.RebootRequired)));

    [Fact]
    public void WindowsKeptTheDriver_TheCopyOfItIsNotNeeded() =>
        Assert.Equal(["2"], Unused(Update("1", "1.0.0.0", "2.0.0.0"), Update("2", "2.0.0.0", "3.0.0.0", InstallResult.KeptCurrent)));

    /// <summary>An install that failed or was cut off may have changed the driver: its copy is the way back by hand.</summary>
    [Fact]
    public void FailedInstalls_KeepOneCopy_UntilALaterOneGoesIn()
    {
        var before = Update("1", "1.0.0.0", "2.0.0.0");
        var first = Update("2", "2.0.0.0", "3.0.0.0", InstallResult.Failed);
        var second = Update("3", "2.0.0.0", "3.0.0.0", InstallResult.Failed);

        Assert.Equal(["2"], Unused(before, first, second));
        Assert.Equal(["1", "2", "3"], Unused(before, first, second, Update("4", "2.0.0.0", "3.0.0.0")));
    }

    /// <summary>The first attempt was recorded as failed although the driver went in: only its copy has the one from before.</summary>
    [Theory]
    [InlineData(InstallResult.Failed, new string[0])]
    [InlineData(InstallResult.KeptCurrent, new[] { "2" })]
    public void AFailedInstallThatChangedTheDriver_KeepsItsCopy(InstallResult second, string[] unused) =>
        Assert.Equal(unused, Unused(Update("1", "1.0.0.0", "2.0.0.0", InstallResult.Failed), Update("2", "2.0.0.0", "3.0.0.0", second)));

    [Fact]
    public void AnEntryWithAnEmptyFolderName_IsNoFolder() =>
        Assert.Empty(Unused(Update("1", "1.0.0.0", "2.0.0.0", backup: " "), Update("2", "2.0.0.0", "3.0.0.0")));

    /// <summary>Two cards with one driver share its copy, under the first one's entry ID.</summary>
    [Fact]
    public void ASharedCopy_StaysWhileOneOfTheDevicesNeedsIt()
    {
        var first = Update("1", "1.0.0.0", "2.0.0.0");
        var second = Update("2", "1.0.0.0", "2.0.0.0", device: "PCI\\B\\1", backup: "1");
        var later = Update("3", "2.0.0.0", "3.0.0.0");

        Assert.Empty(Unused(first, second, later));
        Assert.Equal(["1"], Unused(first, second, later, Update("4", "2.0.0.0", "3.0.0.0", device: "PCI\\B\\1")));
    }

    [Fact]
    public void ARemovedPart_KeepsItsCopyUntilTheUndo()
    {
        string part = nameof(GpuOption.BugReportToolOff);
        var driver = Update("1", "1.0.0.0", "2.0.0.0");

        Assert.Empty(Unused(driver, Option("2", part)));
        Assert.Empty(Unused(driver, Option("2", part, InstallResult.Failed)));
        Assert.Equal(["2"], Unused(driver, Option("2", part), Option("3", part, InstallResult.RolledBack, backup: null)));
        Assert.Equal(["2"], Unused(driver, Option("2", part), Option("3", part, InstallResult.RolledBack, backup: null), Option("4", part)));
    }

    [Fact]
    public void AnOptionOfANewerVersion_KeepsItsCopy() => Assert.Empty(Unused(Option("1", "SomethingNew"), Option("2", "SomethingNew")));
}
