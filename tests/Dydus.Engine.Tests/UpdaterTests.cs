using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine.Tests;

public class UpdaterTests
{
    private static readonly DriverVersion _new = new(2, 0, 0, 0);

    private static Device Runs(string? version) =>
        new() { InstanceId = "PCI\\A\\1", Driver = version is null ? null : new InstalledDriver { Version = version } };

    private static InstallAttempt Attempt(InstallOutcome outcome, bool reboot = false, string? error = null) => new(outcome, reboot, error);

    [Fact]
    public void InfResult_NewDriverActive_Installed()
    {
        // "2.0" and "2.0.0.0" are the same version.
        Assert.Equal((InstallResult.Installed, null), Updater.InfResult(Attempt(InstallOutcome.Installed), _new, Runs("2.0")));
    }

    [Theory]
    [InlineData("2.0.0.0")]
    [InlineData("1.0.0.0")]
    public void InfResult_RestartNeeded_RebootRequired_WhicheverDriverRunsNow(string running)
    {
        Assert.Equal(
            (InstallResult.RebootRequired, "restart Windows to finish"),
            Updater.InfResult(Attempt(InstallOutcome.Installed, reboot: true), _new, Runs(running)));
    }

    [Theory]
    [InlineData("1.0.0.0", "Windows reported success, but the device still runs 1.0.0.0")]
    [InlineData(null, "Windows reported success, but the device still runs no driver")]
    public void InfResult_SuccessButTheOldDriverRuns_Failed(string? running, string message)
    {
        // WHY a failure: the history must not offer a rollback of a driver that never became active.
        Assert.Equal((InstallResult.Failed, message), Updater.InfResult(Attempt(InstallOutcome.Installed), _new, Runs(running)));
    }

    [Fact]
    public void InfResult_SuccessButTheDeviceIsGone_Failed()
    {
        Assert.Equal(
            (InstallResult.Failed, "Windows reported success, but the device still runs no driver"),
            Updater.InfResult(Attempt(InstallOutcome.Installed), _new, null));
    }

    [Fact]
    public void InfResult_NotBetter_KeptCurrent()
    {
        Assert.Equal(
            (InstallResult.KeptCurrent, "Windows ranked the new driver as not better and kept the current one"),
            Updater.InfResult(Attempt(InstallOutcome.NotBetter), _new, Runs("1.0.0.0")));
    }

    [Fact]
    public void InfResult_NoDevice_Failed()
    {
        Assert.Equal((InstallResult.Failed, "the device is no longer present"), Updater.InfResult(Attempt(InstallOutcome.NoDevice), _new, null));
    }

    [Fact]
    public void InfResult_Failed_KeepsWindowsError()
    {
        Assert.Equal((InstallResult.Failed, "Access is denied."), Updater.InfResult(Attempt(InstallOutcome.Failed, error: "Access is denied."), _new, Runs("1.0.0.0")));
    }

    [Fact]
    public void Outcome_AllSucceeded_CountsKeptCurrentAndRestartAsSuccess()
    {
        static HistoryEntry With(InstallResult result) => new(
            "1", DateTimeOffset.UnixEpoch, "D", "D", "ID", new HistoryDriver(null, null, null, null), new HistoryDriver(null, null, null, null), null, "Test", result, null, null);

        var fine = new UpdateOutcome([With(InstallResult.Installed), With(InstallResult.KeptCurrent), With(InstallResult.RebootRequired)], UpdateStop.Completed);
        var failed = new UpdateOutcome([With(InstallResult.Installed), With(InstallResult.Failed)], UpdateStop.Completed);

        Assert.True(fine.AllSucceeded);
        Assert.True(fine.RebootRequired);
        Assert.False(failed.AllSucceeded);
        Assert.False(failed.RebootRequired);
    }
}
