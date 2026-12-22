using Dydus.Core.Hardware;
using Dydus.Core.History;

namespace Dydus.Engine.Tests;

/// <summary>An install that a crash cut off must still have its entry, and with it the way back to the old driver.</summary>
public sealed class HistoryFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    private string FilePath => Path.Combine(_dir, "history.json");

    private string NotePath => Path.Combine(_dir, "installing.json");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static HistoryEntry Entry(string id, InstallResult result = InstallResult.Failed, string? newVersion = "2.0.0.0") => new(
        id, DateTimeOffset.UnixEpoch, @"PCI\1", "Device", "PCI\\X", new HistoryDriver("1.0.0.0", null, null, "oem1.inf"),
        new HistoryDriver(newVersion, null, null, null), id, "Microsoft Update Catalog x", result, null, null);

    private static Device Runs(string? version) => new()
    {
        InstanceId = @"pci\1",
        Driver = version is null ? null : new InstalledDriver { Version = version, InfPath = "oem2.inf", Provider = "Maker" },
    };

    /// <summary>A history whose process ended in the middle of an install: the note stays, as a crash leaves it.</summary>
    private void CutOff(HistoryEntry entry)
    {
        var running = HistoryFile.OpenUnchecked(FilePath);
        running.BeginInstall(entry);
        string note = ReadShared(NotePath);
        running.Add(entry);
        File.WriteAllText(NotePath, note);
        InstallHistory.Empty.Save(FilePath);
    }

    private static string ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    [Fact]
    public void CutOffAfterTheDriverChanged_IsInstalledAndCanBeRolledBack()
    {
        CutOff(Entry("a"));

        var history = HistoryFile.OpenUnchecked(FilePath, () => [Runs("2.0.0.0")]).Current;

        var entry = Assert.Single(history.Entries);
        Assert.Equal(InstallResult.Installed, entry.Result);
        Assert.Equal("oem2.inf", entry.New.InfName);
        Assert.Equal("a", entry.BackupFolder);
        Assert.Equal(InstallReason.Interrupted, InstallReasons.Of(entry));
        Assert.True(Rollback.CanRollBack(history, entry));
    }

    [Theory]
    [InlineData("1.0.0.0")]
    [InlineData("3.0.0.0")]
    [InlineData(null)]
    public void CutOffAndAnotherDriverRuns_IsAFailure(string? running)
    {
        CutOff(Entry("a"));

        var entry = Assert.Single(HistoryFile.OpenUnchecked(FilePath, () => [Runs(running)]).Current.Entries);

        Assert.Equal(InstallResult.Failed, entry.Result);
        Assert.Equal(HistoryFile.InterruptedReason, entry.Message);
    }

    [Theory]
    [InlineData("32.0.16.2147", InstallResult.Installed)]
    [InlineData("1.0.0.0", InstallResult.Failed)]
    public void CutOffWithoutAKnownVersion_ANewerDriverIsThisInstall(string running, InstallResult expected)
    {
        CutOff(Entry("a", newVersion: null));

        Assert.Equal(expected, Assert.Single(HistoryFile.OpenUnchecked(FilePath, () => [Runs(running)]).Current.Entries).Result);
    }

    [Fact]
    public void OnlyLookingChangesNothing_TheNextRunSavesIt()
    {
        CutOff(Entry("a"));
        HistoryFile.OpenUnchecked(FilePath, () => [Runs("2.0.0.0")]);
        Assert.Empty(InstallHistory.Load(FilePath).Entries);
        Assert.True(File.Exists(NotePath));

        HistoryFile.OpenUnchecked(FilePath, () => [Runs("2.0.0.0")]).Add(Entry("b"));

        Assert.Equal(["a", "b"], InstallHistory.Load(FilePath).Entries.Select(e => e.Id));
        Assert.False(File.Exists(NotePath));
    }

    [Fact]
    public void ANewInstallDoesNotLoseTheOneCutOffBefore()
    {
        CutOff(Entry("a"));

        var history = HistoryFile.OpenUnchecked(FilePath, () => [Runs("2.0.0.0")]);
        history.BeginInstall(Entry("b"));

        Assert.Equal("a", Assert.Single(InstallHistory.Load(FilePath).Entries).Id);
        history.Add(Entry("b"));
        Assert.False(File.Exists(NotePath));
    }

    /// <summary>Two AMD cards: both have the driver, the second one's entry waits for its row, and the audio driver goes in meanwhile.</summary>
    [Fact]
    public void ASecondInstallBeforeEveryEntryIsRecorded_StillNamesTheOpenOne()
    {
        var running = HistoryFile.OpenUnchecked(FilePath);
        running.BeginInstall(Entry("card1"), Entry("card2"));
        running.Add(Entry("card1", InstallResult.Installed));
        running.BeginInstall(Entry("audio"));
        string copy = Directory.CreateDirectory(Path.Combine(_dir, "crash")).FullName;
        File.WriteAllText(Path.Combine(copy, "installing.json"), ReadShared(NotePath));
        File.Copy(FilePath, Path.Combine(copy, "history.json"));

        var found = HistoryFile.OpenUnchecked(Path.Combine(copy, "history.json"), () => [Runs("2.0.0.0")]).Current.Entries;

        Assert.Equal(["card1", "card2", "audio"], found.Select(e => e.Id));
        Assert.Equal((InstallResult.Installed, "card2", "card1"), (found[1].Result, found[1].BackupFolder, found[1].Run));
        running.Add(Entry("audio", InstallResult.Installed));
        Assert.True(File.Exists(NotePath));
        running.Add(Entry("card2", InstallResult.Installed));
        Assert.False(File.Exists(NotePath));
    }

    [Fact]
    public void WhileAnInstallRuns_AReaderDoesNotCallItCutOff()
    {
        var running = HistoryFile.OpenUnchecked(FilePath);
        running.BeginInstall(Entry("a"));

        Assert.Empty(HistoryFile.OpenUnchecked(FilePath, () => [Runs("2.0.0.0")]).Current.Entries);

        running.Add(Entry("a", InstallResult.Installed));
        Assert.False(File.Exists(NotePath));
        Assert.Equal(InstallResult.Installed, Assert.Single(HistoryFile.OpenUnchecked(FilePath).Current.Entries).Result);
    }

    [Fact]
    public void ANoteCutOffWhileItWasWritten_IsNoInstall()
    {
        File.WriteAllText(NotePath, "{ \"schemaVer");

        Assert.Empty(HistoryFile.OpenUnchecked(FilePath, () => [Runs("2.0.0.0")]).Current.Entries);
    }

    [Fact]
    public void OnlyAnEntryThatNeedsARestartGetsTheMark()
    {
        var history = HistoryFile.OpenUnchecked(FilePath, session: () => "s");

        history.Add(Entry("a", InstallResult.Installed));
        history.Add(Entry("b", InstallResult.RebootRequired));

        Assert.Equal([null, "s"], history.Current.Entries.Select(e => e.Session));
    }

    /// <summary>The next start tells about it once; what the user chose for after the restart stays when more is installed.</summary>
    [Fact]
    public void ADriverThatNeedsARestart_IsNotedForTheNextStart()
    {
        string note = Path.Combine(_dir, "restart.json");
        var history = HistoryFile.OpenUnchecked(FilePath, session: () => "s");
        history.Add(Entry("a", InstallResult.Installed));
        Assert.False(File.Exists(note));

        history.Add(Entry("b", InstallResult.RebootRequired));
        (RestartNote.Load(note)! with { LeftOut = ["PCI\\Y"] }).Save(note);
        history.Add(Entry("c", InstallResult.RebootRequired));

        Assert.Equal(["PCI\\Y"], RestartNote.Load(note)!.LeftOut);
        Assert.False(RestartNote.Load(note)!.Continue);
    }

    /// <summary>A rollback or a restore after the run: the rest of that run must not go in by itself any more, only after a new click.</summary>
    [Fact]
    public void AnotherRunAfterwards_NothingGoesOnByItself()
    {
        string note = Path.Combine(_dir, "restart.json");
        HistoryFile.OpenUnchecked(FilePath, session: () => "s").Add(Entry("a", InstallResult.RebootRequired));
        (RestartNote.Load(note)! with { LeftOut = [], Continue = true }).Save(note);

        HistoryFile.OpenUnchecked(FilePath, session: () => "s").Add(Entry("b", InstallResult.Installed));

        var after = RestartNote.Load(note)!;
        Assert.Equal("s", after.Session);
        Assert.Null(after.LeftOut);
        Assert.False(after.Continue);
    }

    /// <summary>The whole run is told about, not only the drivers that needed the restart; an older run is not.</summary>
    [Fact]
    public void AfterTheRestart_EveryEntryOfThoseRuns()
    {
        var older = HistoryFile.OpenUnchecked(FilePath, session: () => "before");
        older.Add(Entry("old", InstallResult.RebootRequired));
        var run = HistoryFile.OpenUnchecked(FilePath, session: () => "s");
        run.Add(Entry("a", InstallResult.Installed));
        run.Add(Entry("b", InstallResult.RebootRequired));
        run.Add(Entry("c"));

        Assert.Equal(["a", "b", "c"], AfterRestart.Entries(run.Current, "s").Select(e => e.Id));
        Assert.Empty(AfterRestart.Entries(run.Current, "other"));
    }
}
