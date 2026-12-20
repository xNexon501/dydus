using Dydus.Core.History;

namespace Dydus.Engine.Tests;

public class HistoryRunsTests
{
    private static readonly DateTimeOffset _start = new(2026, 12, 12, 18, 12, 0, TimeSpan.FromHours(1));

    private static HistoryEntry Entry(int id, InstallResult result = InstallResult.Installed, string? message = null, string? run = "r", double minute = 0, string source = "Microsoft Update Catalog x") => new(
        id.ToString(System.Globalization.CultureInfo.InvariantCulture), _start.AddMinutes(minute), $"PCI\\{id}", $"Device {id}", "PCI\\X",
        new HistoryDriver("1.0", null, null, "oem1.inf"), new HistoryDriver("2.0", null, null, null), null, source, result, message, null, Run: run);

    private static IReadOnlyList<HistoryRun> Runs(params HistoryEntry[] entries) => HistoryRuns.From(new InstallHistory(1, entries));

    private static string Ids(IEnumerable<HistoryEntry> entries) => string.Join(' ', entries.Select(e => e.Id));

    [Fact]
    public void NewestRunFirst_EntriesOfOneRunTogether()
    {
        var runs = Runs(Entry(1, run: "a"), Entry(2, run: "a"), Entry(3, run: "b"));

        Assert.Equal(["3", "1 2"], runs.Select(r => Ids(r.Shown)));
        Assert.Equal("1", runs[1].Id);
        Assert.Equal((2, 2, false), (runs[1].Planned, runs[1].Installed, runs[1].Stopped));
    }

    [Fact]
    public void Options_StayBelowTheDriver_AlsoOnesThatFailed_AndAreNeverFolded()
    {
        var option = new HistoryOption("OverlaysOff", []);
        var run = Runs([
            Entry(1),
            Entry(2, InstallResult.Failed) with { Option = option },
            .. Enumerable.Range(3, 5).Select(i => Entry(i) with { Option = option })])[0];

        Assert.Equal("1 2 3 4 5 6 7", Ids(run.Shown));
        Assert.Empty(run.Folded);
        Assert.Equal((1, 1), (run.Planned, run.Installed));
    }

    [Fact]
    public void RunIds_WinOverTheTime()
    {
        Assert.Equal(2, Runs(Entry(1, run: "a"), Entry(2, run: "b", minute: 1)).Count);
        Assert.Single(Runs(Entry(1, run: "a"), Entry(2, run: "a", minute: 45)));
    }

    [Fact]
    public void OldEntriesWithoutARun_GoByTheTime()
    {
        var runs = Runs(Entry(1, run: null), Entry(2, run: null, minute: 9), Entry(3, run: null, minute: 18), Entry(4, run: null, minute: 40), Entry(5, run: "new", minute: 41));

        Assert.Equal(["5", "4", "1 2 3"], runs.Select(r => Ids(r.Shown)));
    }

    [Fact]
    public void AnOldRollback_IsARunOfItsOwn()
    {
        var runs = Runs(
            Entry(1, run: null),
            Entry(2, InstallResult.RolledBack, run: null, minute: 1, source: Rollback.SourcePrefix + "1"),
            Entry(3, run: null, minute: 2));

        Assert.Equal(["3", "2", "1"], runs.Select(r => Ids(r.Shown)));
        Assert.Equal([false, true, false], runs.Select(r => r.IsRollback));
    }

    [Fact]
    public void AnOldGraphicsCardUpdate_IsARunOfItsOwn_WithItsAudioDriver()
    {
        const string Package = "AMD Software: Adrenalin Edition 26.11.2";
        var runs = Runs(
            Entry(1, run: null),
            Entry(2, run: null, minute: 5, source: Package) with { MatchedId = @"PCI\VEN_1002&DEV_73BF" },
            Entry(3, run: null, minute: 6, source: Package) with { MatchedId = @"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01" },
            Entry(4, run: null, minute: 8));

        Assert.Equal(["4", "2 3", "1"], runs.Select(r => Ids(r.Shown)));
    }

    [Fact]
    public void FailuresFirst_ThenProblems_ThenTheInstalled()
    {
        var run = Assert.Single(Runs(
            Entry(1),
            Entry(2, message: GpuUpdater.ProblemAfterInstallStart + " (Code 31)"),
            Entry(3, InstallResult.RebootRequired, Updater.RestartReason),
            Entry(4, InstallResult.Failed, "the download timed out")));

        Assert.Equal("4 2 1 3", Ids(run.Shown));
        Assert.Empty(run.Folded);
        Assert.Equal(3, run.Installed);
    }

    [Fact]
    public void ManyDrivers_AreFolded_ButNeverASingleOne()
    {
        Assert.Equal(4, Runs(Entry(1), Entry(2), Entry(3), Entry(4))[0].Shown.Count);

        var five = Runs(Entry(1), Entry(2), Entry(3), Entry(4), Entry(5))[0];
        Assert.Equal(("1 2 3", "4 5"), (Ids(five.Shown), Ids(five.Folded)));
    }

    [Fact]
    public void KeptDrivers_AreAlwaysFolded()
    {
        var run = Assert.Single(Runs(Entry(1, InstallResult.KeptCurrent, "Windows ranked the new driver as not better and kept the current one"), Entry(2)));

        Assert.Equal(("2", "1"), (Ids(run.Shown), Ids(run.Folded)));
        Assert.False(run.Stopped);
        Assert.Equal((2, 1), (run.Planned, run.Installed));
    }

    [Fact]
    public void CancelledDrivers_AreOnlyCounted()
    {
        var run = Assert.Single(Runs(Entry(1), Entry(2, InstallResult.Failed, Updater.CancelledReason), Entry(3, InstallResult.Failed, Updater.CancelledReason)));

        Assert.Equal("1", Ids(run.Shown));
        Assert.Empty(run.Folded);
        Assert.True(run.Stopped);
        Assert.Equal((3, 1), (run.Planned, run.Installed));
    }

    [Theory]
    [InlineData(Updater.CancelledReason)]
    [InlineData(Updater.NoRestorePointReason)]
    public void ARunThatTriedNothing_IsLeftOut(string reason) =>
        Assert.Empty(Runs(Entry(1, InstallResult.Failed, reason), Entry(2, InstallResult.Failed, reason)));

    [Fact]
    public void HistoryFile_NamesTheRunAfterItsFirstEntry()
    {
        string folder = Directory.CreateTempSubdirectory("dydus-runs-").FullName;
        try
        {
            string path = Path.Combine(folder, "history.json");
            var first = HistoryFile.OpenUnchecked(path);
            first.Add(Entry(1, run: null));
            first.Add(Entry(2, run: null));
            HistoryFile.OpenUnchecked(path).Add(Entry(3, run: null));

            Assert.Equal(["1", "1", "3"], HistoryFile.OpenUnchecked(path).Current.Entries.Select(e => e.Run));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void AmdReleases_GoNextToWindowsNumbers()
    {
        var entry = AmdDriverInstall.WithReleases(Entry(1), "26.8.2", "26.11.2");

        Assert.Equal(("1.0", "26.8.2"), (entry.Old.Version, entry.Old.Release));
        Assert.Equal(("2.0", "26.11.2"), (entry.New.Version, entry.New.Release));
    }
}
