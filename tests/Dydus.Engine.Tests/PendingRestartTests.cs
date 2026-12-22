using Dydus.Core.History;

namespace Dydus.Engine.Tests;

public class PendingRestartTests
{
    private static readonly DateTimeOffset _windowsStarted = new(2026, 12, 13, 8, 0, 0, TimeSpan.FromHours(1));

    private static readonly RunningWindows _windows = new(_windowsStarted, "now");

    private static HistoryEntry Entry(InstallResult result, string? message, int minutesAfterStart) => new(
        "1", _windowsStarted.AddMinutes(minutesAfterStart), "PCI\\1", "Device", "PCI\\X",
        new HistoryDriver("1.0", null, null, "oem1.inf"), new HistoryDriver("2.0", null, null, null), null, "x", result, message, null);

    [Theory]
    [InlineData(InstallResult.RebootRequired, null, true)]
    [InlineData(InstallResult.RebootRequired, Updater.RestartReason, true)]
    [InlineData(InstallResult.RolledBack, Updater.RestartReason, true)]
    [InlineData(InstallResult.RolledBack, Updater.RestartReason + "; the device was enabled", true)]
    [InlineData(InstallResult.RolledBack, null, false)]
    [InlineData(InstallResult.Installed, null, false)]
    [InlineData(InstallResult.Failed, null, false)]
    public void OnlyADriverThatAskedForARestart(InstallResult result, string? message, bool due) =>
        Assert.Equal(due, PendingRestart.IsDue(Entry(result, message, 5), _windows));

    [Theory]
    [InlineData(InstallResult.Failed)]
    [InlineData(InstallResult.KeptCurrent)]
    public void AnAddonThatAskedForARestart(InstallResult result) =>
        Assert.True(PendingRestart.IsDue(Entry(result, "x", 5) with { RestartNeeded = true }, _windows));

    [Fact]
    public void NotAfterWindowsWasRestarted()
    {
        var before = Entry(InstallResult.RebootRequired, Updater.RestartReason, -5);

        Assert.False(PendingRestart.IsDue(new InstallHistory(1, [before]), _windows));
        Assert.True(PendingRestart.IsDue(new InstallHistory(1, [before, Entry(InstallResult.RebootRequired, null, 1), Entry(InstallResult.Installed, null, 2)]), _windows));
    }

    /// <summary>Set back after the restart, the clock makes the entry look newer than the restart; the mark does not.</summary>
    [Fact]
    public void WithAMark_TheClockDoesNotMatter()
    {
        Assert.False(PendingRestart.IsDue(Entry(InstallResult.RebootRequired, null, 60) with { Session = "before" }, _windows));
        Assert.True(PendingRestart.IsDue(Entry(InstallResult.RebootRequired, null, -60) with { Session = "now" }, _windows));
        Assert.False(PendingRestart.IsDue(Entry(InstallResult.RebootRequired, null, 60) with { Session = "before" }, _windows with { Mark = null }));
    }
}
