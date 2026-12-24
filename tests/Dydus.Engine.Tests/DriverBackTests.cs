using Dydus.Core.Hardware;
using Dydus.Core.History;

namespace Dydus.Engine.Tests;

public class DriverBackTests
{
    private const string Id = @"PCI\VEN_8086&DEV_2725\1";

    private static readonly RunningWindows _windows = new(new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.Zero), "now");

    private static Device Dev(string? version, string id = Id) => new()
    {
        InstanceId = id,
        Driver = version is null ? null : new InstalledDriver { Version = version },
    };

    private static HistoryEntry Entry(string from, string to, InstallResult result = InstallResult.Installed, string id = Id) => new(
        "1", new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero), id, "Wi-Fi", "X",
        new HistoryDriver(from, null, null, null), new HistoryDriver(to, null, null, null), null, "Microsoft Update Catalog x", result, null, null);

    private static HistoryEntry? Find(string? now, params HistoryEntry[] entries) =>
        DriverBack.Find(new InstallHistory(InstallHistory.CurrentSchemaVersion, entries), Dev(now), _windows);

    [Theory]
    [InlineData("23.0.0.1", true)] // the one it had before
    [InlineData("23.5.0.0", true)] // another one, still older
    [InlineData("24.40.0.4", false)] // the one DYDUŚ installed
    [InlineData("24.60.0.0", false)] // a newer one
    [InlineData("not a version", false)]
    [InlineData(null, false)]
    public void ByVersion(string? now, bool found) => Assert.Equal(found, Find(now, Entry("23.0.0.1", "24.40.0.4")) is not null);

    /// <summary>Windows' general sound driver has a higher number than the maker's that took its place.</summary>
    [Fact]
    public void WindowsGeneralDriver_IsBack()
    {
        var entry = Entry("10.0.26100.9818", "6.0.9844.1");
        Assert.Same(entry, Find("10.0.26100.9818", entry));

        // A newer general one says nothing: Windows may have been upgraded, and it may be what the user wants now.
        Assert.Null(Find("10.0.28000.1", entry));
    }

    [Fact]
    public void RolledBackInDydus_IsNotNews() => Assert.Null(Find(
        "23.0.0.1", Entry("23.0.0.1", "24.40.0.4"), Entry("24.40.0.4", "23.0.0.1", InstallResult.RolledBack)));

    /// <summary>A failed try after it changes nothing: the device had the newer driver, and it is gone.</summary>
    [Fact]
    public void OnlyWhatWentIn_Counts()
    {
        var installed = Entry("23.0.0.1", "24.40.0.4");
        Assert.Same(installed, Find("23.0.0.1", installed, Entry("24.40.0.4", "24.60.0.0", InstallResult.Failed)));
        Assert.Null(Find("23.0.0.1", Entry("23.0.0.1", "24.40.0.4", InstallResult.KeptCurrent)));
        Assert.Null(Find("23.0.0.1", installed with { Addon = "ext 1.0" }));
        Assert.Null(Find("23.0.0.1", Entry("23.0.0.1", "24.40.0.4", id: Id + "2")));
    }

    [Fact]
    public void WaitingForARestart_IsNotBack()
    {
        var entry = Entry("23.0.0.1", "24.40.0.4", InstallResult.RebootRequired);
        Assert.Null(Find("23.0.0.1", entry with { Session = "now" }));
        Assert.NotNull(Find("23.0.0.1", entry with { Session = "before" }));
    }

    [Fact]
    public void NothingKnown_NothingSaid()
    {
        Assert.Null(DriverBack.Find(null, Dev("1.0.0.0"), _windows));
        Assert.Null(Find("1.0.0.0"));

        // NVIDIA's setup that waits for a restart leaves an entry without a version.
        var entry = Entry("23.0.0.1", "24.40.0.4");
        Assert.Null(Find("23.0.0.1", entry with { New = new HistoryDriver(null, null, null, null, "621.47") }));
        Assert.Null(DriverBack.Find(new InstallHistory(1, [entry]), Dev("23.0.0.1") with { DriverUnread = true }, _windows));
    }
}
