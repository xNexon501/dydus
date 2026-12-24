using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Settings;
using Dydus.Windows;

namespace Dydus.Engine.Tests;

public class RollbackTests
{
    private static HistoryEntry Entry(
        string id,
        InstallResult result,
        string? oldVersion = "1.0.0.0",
        string? oldInf = "oem1.inf",
        string newVersion = "2.0.0.0",
        string device = "PCI\\A\\1") => new(
        id,
        DateTimeOffset.UnixEpoch,
        device,
        "Device",
        "PCI\\VEN_1",
        new HistoryDriver(oldVersion, null, null, oldInf),
        new HistoryDriver(newVersion, null, null, null),
        null,
        "Test",
        result,
        null,
        null);

    private static InstallHistory History(params HistoryEntry[] entries) => new(InstallHistory.CurrentSchemaVersion, entries);

    /// <summary>
    /// A driver that ships with Windows names no catalog file and was never backed up: it must not be refused for that.
    /// The same INF in a backup is refused, a backed-up package always has its own catalog.
    /// </summary>
    [Fact]
    public void Unsigned_InfWithoutACatalog_PassesOnlyAsWindowsOwnDriver()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Reads Windows' own driver and its system catalogs.");
        var platform = TargetPlatform.FromSystemInfo(SystemInfoReader.Read())!;
        string inf = DriverBackup.DriverStoreInf("display.inf");

        Assert.Null(Rollback.Unsigned(inf, platform, inbox: true, out _));
        Assert.Equal("the INF names no catalog file", Rollback.Unsigned(inf, platform, inbox: false, out _));
    }

    /// <summary>The rolled-back driver is still the newest one; without a rule the next check offers and ticks it again.</summary>
    [Fact]
    public void RulesAgainst_HideTheRolledBackUpdate_AndNothingNewer()
    {
        var device = new Device { InstanceId = "PCI\\A\\1", HardwareIds = ["PCI\\VEN_1"] };
        var rule = Assert.Single(Rollback.RulesAgainst(Entry("1", InstallResult.Installed), [device]));

        Assert.Equal(new IgnoredUpdate("PCI\\A\\1", "Device", "2.0.0.0"), rule);
        Assert.True(rule.Matches("pci\\a\\1", "2.0.0.0"));
        Assert.False(rule.Matches("PCI\\A\\1", "2.0.0.1"));
    }

    [Fact]
    public void RulesAgainst_AlsoCoverTheVersionTheSourceListed() =>
        Assert.Equal(["2.0.0.0", "2.5.0.0"], Rollback.RulesAgainst(Entry("1", InstallResult.Installed) with { OfferedVersion = "2.5.0.0" }, []).Select(r => r.Version));

    [Fact]
    public void RulesAgainst_AreNoneForAGraphicsCard_AndWithoutAVersion()
    {
        var card = new Device { InstanceId = "PCI\\A\\1", ClassName = "Display", HardwareIds = ["PCI\\VEN_10DE&DEV_2786&SUBSYS_40E51458&REV_A1"] };
        var entry = Entry("1", InstallResult.Installed);

        Assert.Empty(Rollback.RulesAgainst(entry, [card]));
        Assert.Empty(Rollback.RulesAgainst(entry with { New = new HistoryDriver(null, null, null, null) }, []));
    }

    /// <summary>An add-on leaves the driver alone: nothing to roll back, and no reason to keep an earlier update from it.</summary>
    [Fact]
    public void AddonEntry_CannotBeRolledBack_AndDoesNotBlockTheUpdateBeforeIt()
    {
        var update = Entry("1", InstallResult.Installed);
        var addon = Entry("2", InstallResult.Installed, "2.0.0.0") with { Addon = "ext 3.0.0.0" };
        var history = History(update, addon);

        Assert.True(Rollback.CanRollBack(history, update));
        Assert.False(Rollback.CanRollBack(history, addon));
        Assert.Null(Rollback.Prepare(history, "2", out var problem));
        Assert.Contains("only an add-on", problem!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InstalledNow_IsTheEntryWhoseDriverTheDeviceRuns()
    {
        var device = new Device { InstanceId = "pci\\a\\1", Driver = new InstalledDriver { Version = "2.0.0.0" } };
        var update = Entry("1", InstallResult.Installed);

        Assert.Same(update, Rollback.InstalledNow(History(update, Entry("2", InstallResult.Failed, newVersion: "3.0.0.0")), device));
        Assert.Null(Rollback.InstalledNow(History(update), device with { InstanceId = "PCI\\B\\1" }));

        // Changed outside DYDUŚ since, or already put back.
        Assert.Null(Rollback.InstalledNow(History(update), device with { Driver = new InstalledDriver { Version = "2.1.0.0" } }));
        Assert.Null(Rollback.InstalledNow(History(update, Entry("2", InstallResult.RolledBack, "2.0.0.0", newVersion: "2.0.0.0")), device));
    }

    [Fact]
    public void CanRollBack_OnlyInstalledEntriesWithAnOldDriver()
    {
        HistoryEntry[] entries =
        [
            Entry("1", InstallResult.Installed, device: "D1"),
            Entry("2", InstallResult.RebootRequired, device: "D2"),
            Entry("3", InstallResult.Failed, device: "D3"),
            Entry("4", InstallResult.RolledBack, device: "D4"),
            Entry("5", InstallResult.KeptCurrent, device: "D5"),
            Entry("6", InstallResult.Installed, null, null, device: "D6"),
            Entry("7", InstallResult.Installed, "1.0.0.0", null, device: "D7"),
            Entry("8", InstallResult.Installed, "not a version", "oem1.inf", device: "D8"),
        ];
        var history = History(entries);

        Assert.Equal(["1", "2"], entries.Where(e => Rollback.CanRollBack(history, e)).Select(e => e.Id));
    }

    [Fact]
    public void CanRollBack_OnlyTheNewestChangeOnADevice()
    {
        var first = Entry("1", InstallResult.Installed, "1.0.0.0", newVersion: "2.0.0.0");
        var second = Entry("2", InstallResult.Installed, "2.0.0.0", newVersion: "3.0.0.0");
        var history = History(first, second);

        Assert.False(Rollback.CanRollBack(history, first));
        Assert.Same(second, Rollback.NewerChange(history, first));
        Assert.True(Rollback.CanRollBack(history, second));
    }

    [Fact]
    public void CanRollBack_NotAgainAfterARollback()
    {
        var install = Entry("1", InstallResult.Installed);
        var rollback = Entry("2", InstallResult.RolledBack, "2.0.0.0", "oem2.inf", "1.0.0.0");

        Assert.False(Rollback.CanRollBack(History(install, rollback), install));
    }

    [Fact]
    public void CanRollBack_LaterEntriesThatChangedNothingDontCount()
    {
        var install = Entry("1", InstallResult.Installed);
        var history = History(
            install,
            Entry("2", InstallResult.Failed, "2.0.0.0", newVersion: "3.0.0.0"),
            Entry("3", InstallResult.KeptCurrent, "2.0.0.0", newVersion: "3.0.0.0"),
            Entry("4", InstallResult.Installed, device: "PCI\\OTHER\\1"));

        Assert.True(Rollback.CanRollBack(history, install));
    }

    [Fact]
    public void NewerChange_MatchesTheDeviceCaseInsensitively()
    {
        var install = Entry("1", InstallResult.Installed, device: "PCI\\VEN_8086&DEV_1\\3&1");
        var later = Entry("2", InstallResult.Installed, "2.0.0.0", newVersion: "3.0.0.0", device: "pci\\ven_8086&dev_1\\3&1");

        Assert.Same(later, Rollback.NewerChange(History(install, later), install));
    }

    [Fact]
    public void DeviceStateProblem_NoneWhenTheDeviceRunsTheNewDriver()
    {
        // Same version written differently ("2.0" vs "2.0.0.0") is the same driver.
        Assert.Null(Rollback.DeviceStateProblem(Entry("1", InstallResult.Installed), present: true, "2.0"));
    }

    [Fact]
    public void DeviceStateProblem_DeviceGone()
    {
        var problem = Rollback.DeviceStateProblem(Entry("1", InstallResult.Installed), present: false, null);

        Assert.NotNull(problem);
        Assert.False(problem.InvalidRequest);
    }

    [Theory]
    [InlineData("3.0.0.0")]
    [InlineData("1.0.0.0")]
    [InlineData(null)]
    public void DeviceStateProblem_DriverChangedOutsideDydus(string? current)
    {
        var problem = Rollback.DeviceStateProblem(Entry("1", InstallResult.Installed), present: true, current);

        Assert.NotNull(problem);
        Assert.True(problem.InvalidRequest);
        Assert.Contains("changed outside DYDUŚ", problem.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("32.0.15.6140", true)]
    [InlineData("32.0.15.5000", false)]
    [InlineData("32.0.15.4000", false)]
    public void DeviceStateProblem_GpuPackageActiveAfterTheRestartHasNoVersionYet(string current, bool allowed)
    {
        // A vendor package that needed a restart before Windows showed the new driver: the entry has no new version.
        var entry = Entry("1", InstallResult.RebootRequired, oldVersion: "32.0.15.5000") with { New = new HistoryDriver(null, null, null, null) };

        var problem = Rollback.DeviceStateProblem(entry, present: true, current);

        Assert.Equal(allowed, problem is null);
    }

    [Fact]
    public void DeviceStateProblem_UpdateWaitingForARestart()
    {
        var problem = Rollback.DeviceStateProblem(Entry("1", InstallResult.RebootRequired), present: true, "1.0.0.0");

        Assert.NotNull(problem);
        Assert.Contains("Restart Windows first", problem.Message, StringComparison.Ordinal);
    }

    // Prepare: the checks that come before the device is read, so they run without Windows.

    [Fact]
    public void Prepare_UnknownEntry_InvalidRequest()
    {
        var plan = Rollback.Prepare(History(Entry("1", InstallResult.Installed)), "9", out var problem);

        Assert.Null(plan);
        Assert.Equal(new RollbackProblem("no history entry '9'.", true), problem);
    }

    [Theory]
    [InlineData(InstallResult.Failed)]
    [InlineData(InstallResult.KeptCurrent)]
    [InlineData(InstallResult.RolledBack)]
    public void Prepare_EntryThatInstalledNothing_InvalidRequest(InstallResult result)
    {
        var plan = Rollback.Prepare(History(Entry("1", result)), "1", out var problem);

        Assert.Null(plan);
        Assert.Equal(new RollbackProblem($"entry '1' did not install anything ({result}).", true), problem);
    }

    [Theory]
    [InlineData(null, "oem1.inf")]
    [InlineData("not a version", "oem1.inf")]
    [InlineData("1.0.0.0", null)]
    public void Prepare_NoOldDriver_NothingToGoBackTo(string? oldVersion, string? oldInf)
    {
        var plan = Rollback.Prepare(History(Entry("1", InstallResult.Installed, oldVersion, oldInf)), "1", out var problem);

        Assert.Null(plan);
        Assert.NotNull(problem);
        Assert.True(problem.InvalidRequest);
        Assert.Contains("nothing to go back to", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Prepare_NotTheNewestChange_NamesTheNewerEntry()
    {
        var history = History(
            Entry("1", InstallResult.Installed, "1.0.0.0", newVersion: "2.0.0.0"),
            Entry("2", InstallResult.RebootRequired, "2.0.0.0", newVersion: "3.0.0.0"));

        var plan = Rollback.Prepare(history, "1", out var problem);

        Assert.Null(plan);
        Assert.NotNull(problem);
        Assert.True(problem.InvalidRequest);
        Assert.StartsWith("entry '2' changed this device's driver later.", problem.Message, StringComparison.Ordinal);
    }

    // Result: what the history records after Windows put the old driver back (or didn't).

    private static readonly DriverVersion _old = new(1, 0, 0, 0);

    private static Device Runs(string? version) =>
        new() { InstanceId = "PCI\\A\\1", Driver = version is null ? null : new InstalledDriver { Version = version } };

    [Fact]
    public void Result_OldDriverActive_RolledBack()
    {
        Assert.Equal((InstallResult.RolledBack, null), Rollback.Result(new InstallAttempt(InstallOutcome.Installed, false, null), _old, Runs("1.0")));
    }

    [Fact]
    public void Result_NamesADeviceThatCouldNotBeDisabledAgain() =>
        Assert.Equal((InstallResult.RolledBack, "enabled now"), Rollback.Result(new InstallAttempt(InstallOutcome.Installed, false, "enabled now"), _old, Runs("1.0")));

    [Fact]
    public void Result_RestartNeeded_RolledBackWithANote()
    {
        // The device still runs the new driver until the restart; that is expected, not a failure.
        Assert.Equal(
            (InstallResult.RolledBack, "restart Windows to finish"),
            Rollback.Result(new InstallAttempt(InstallOutcome.Installed, true, null), _old, Runs("2.0.0.0")));
    }

    [Fact]
    public void Result_AProblemNextToTheRestartOrTheFailure_NamesBoth()
    {
        Assert.Equal(
            (InstallResult.RolledBack, "restart Windows to finish; enabled now"),
            Rollback.Result(new InstallAttempt(InstallOutcome.Installed, true, "enabled now"), _old, Runs("2.0.0.0")));
        Assert.Equal(
            (InstallResult.Failed, "Windows reported success, but the device runs 2.0.0.0; enabled now"),
            Rollback.Result(new InstallAttempt(InstallOutcome.Installed, false, "enabled now"), _old, Runs("2.0.0.0")));
    }

    [Theory]
    [InlineData("2.0.0.0", "Windows reported success, but the device runs 2.0.0.0")]
    [InlineData(null, "Windows reported success, but the device runs no driver")]
    public void Result_SuccessButAnotherDriverRuns_Failed(string? running, string message)
    {
        Assert.Equal((InstallResult.Failed, message), Rollback.Result(new InstallAttempt(InstallOutcome.Installed, false, null), _old, Runs(running)));
    }

    [Fact]
    public void Result_SuccessButDeviceGone_Failed()
    {
        var (result, message) = Rollback.Result(new InstallAttempt(InstallOutcome.Installed, false, null), _old, null);

        Assert.Equal(InstallResult.Failed, result);
        Assert.Equal("Windows reported success, but the device runs no driver", message);
    }

    [Theory]
    [InlineData(InstallOutcome.NoDevice, null, "the device is not present")]
    [InlineData(InstallOutcome.NotBetter, null, "Windows ranked the old driver as not better and kept the current one")]
    [InlineData(InstallOutcome.Failed, "Access is denied.", "Access is denied.")]
    [InlineData(InstallOutcome.Failed, null, "Windows could not install the old driver")]
    public void Result_WindowsRefused_FailedWithTheReason(InstallOutcome outcome, string? error, string message)
    {
        Assert.Equal((InstallResult.Failed, message), Rollback.Result(new InstallAttempt(outcome, false, error), _old, Runs("2.0.0.0")));
    }

    [Fact]
    public void Entry_SwapsTheDriversAndKeepsNoBackupOrRestorePoint()
    {
        var update = Entry("u1", InstallResult.Installed) with { BackupFolder = "C:\\backup\\u1", RestorePoint = 42, Signer = "Somebody" };
        var time = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

        var rollback = Rollback.Entry(update, "r1", time, InstallResult.RolledBack, "restart Windows to finish", _old);

        Assert.Equal("r1", rollback.Id);
        Assert.Equal(time, rollback.Time);
        Assert.Equal(update.New, rollback.Old);
        Assert.Equal(update.Old, rollback.New);
        Assert.Null(rollback.BackupFolder);
        Assert.Null(rollback.RestorePoint);
        Assert.Null(rollback.Signer);
        Assert.Equal("rollback of u1", rollback.Source);
        Assert.Equal(InstallResult.RolledBack, rollback.Result);
        Assert.Equal("restart Windows to finish", rollback.Message);
        Assert.Equal(update.DeviceInstanceId, rollback.DeviceInstanceId);
        Assert.Equal(update.MatchedId, rollback.MatchedId);
    }

    /// <summary>A Windows update replaced the built-in driver since: the history names the version that really went in.</summary>
    [Fact]
    public void Entry_WindowsDriverWasUpdatedSince_NamesTheVersionThatWentIn()
    {
        var update = Entry("u1", InstallResult.Installed, oldVersion: "10.0.26100.1", oldInf: "hdaudio.inf");

        var rollback = Rollback.Entry(update, "r1", DateTimeOffset.UnixEpoch, InstallResult.RolledBack, null, new DriverVersion(10, 0, 26100, 9818));

        Assert.Equal("10.0.26100.9818", rollback.New.Version);
        Assert.Equal("hdaudio.inf", rollback.New.InfName);
        Assert.Null(rollback.New.Date);
    }

    [Fact]
    public void Entry_ARollbackIsItselfNeverOfferedForRollback()
    {
        var update = Entry("u1", InstallResult.Installed);
        var rollback = Rollback.Entry(update, "r1", DateTimeOffset.UnixEpoch, InstallResult.RolledBack, null, _old);
        var history = History(update, rollback);

        Assert.False(Rollback.CanRollBack(history, update));
        Assert.False(Rollback.CanRollBack(history, rollback));
    }

    private static Device Running(string id, string version, string inf = "oem1.inf") => new()
    {
        InstanceId = id,
        ClassName = "Display",
        HardwareIds = [@"PCI\VEN_10DE&DEV_2684&SUBSYS_00000000&REV_A1"],
        Driver = new InstalledDriver { Version = version, Provider = "NVIDIA", InfPath = inf },
    };

    /// <summary>Two NVIDIA cards share the driver's service: Windows puts the old driver back on both, whichever one was asked for.</summary>
    [Fact]
    public void AlsoPutBack_TheOtherCardThatGotTheOldDriverToo_NotOneThatHadItOrKeptItsOwn()
    {
        var (first, second) = (Entry("1", InstallResult.Installed), Entry("2", InstallResult.RebootRequired, device: "PCI\\B\\1"));
        var history = History(first, second, Entry("3", InstallResult.Installed, device: "PCI\\C\\1"), Entry("4", InstallResult.Installed, device: "PCI\\D\\1"));
        Device[] before = [Running("PCI\\A\\1", "2.0.0.0"), Running("pci\\b\\1", "2.0.0.0"), Running("PCI\\C\\1", "1.0.0.0"), Running("PCI\\D\\1", "2.0.0.0"), Running("PCI\\E\\1", "2.0.0.0")];
        Device[] now = [Running("PCI\\A\\1", "1.0.0.0"), Running("pci\\b\\1", "1.0.0.0"), Running("PCI\\C\\1", "1.0.0.0"), Running("PCI\\D\\1", "2.0.0.0"), Running("PCI\\E\\1", "1.0.0.0")];

        Assert.Equal([second], Rollback.AlsoPutBack(history, first, before, now, new DriverVersion(1, 0, 0, 0)));
    }

    [Fact]
    public void TakesAlong_NvidiaCardsWithTheSameDriverPackage()
    {
        var same = Running("PCI\\B\\1", "2.0.0.0");
        Device[] present = [Running("PCI\\A\\1", "2.0.0.0"), same, Running("PCI\\C\\1", "2.0.0.0", "oem2.inf"), Running("PCI\\D\\1", "2.0.0.0") with { ClassName = "MEDIA" }];

        Assert.Equal([same], Rollback.TakesAlong(Entry("1", InstallResult.Installed), present));
        Assert.Empty(Rollback.TakesAlong(Entry("1", InstallResult.Installed, device: "PCI\\C\\1"), present));
    }

    [Fact]
    public void TakesAlong_AmdCardsToo_ButNotIntels()
    {
        static Device[] Two(string hardwareId) => [Running("PCI\\A\\1", "2.0.0.0") with { HardwareIds = [hardwareId] }, Running("PCI\\B\\1", "2.0.0.0") with { HardwareIds = [hardwareId] }];
        var amd = Two(@"PCI\VEN_1002&DEV_73BF&REV_C1");

        Assert.Equal([amd[1]], Rollback.TakesAlong(Entry("1", InstallResult.Installed), amd));
        Assert.Empty(Rollback.TakesAlong(Entry("1", InstallResult.Installed), Two(@"PCI\VEN_8086&DEV_4680")));
    }
}
