using Dydus.Core.History;

namespace Dydus.Core.Tests.History;

public sealed class RestartNoteTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    private string FilePath => Path.Combine(_dir, "restart.json");

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void SavedAndReadBack()
    {
        new RestartNote("s", Continue: true, ["PCI\\X"], WithoutRestorePoint: true).Save(FilePath);

        var note = RestartNote.Load(FilePath)!;
        Assert.Equal(("s", true, true), (note.Session, note.Continue, note.WithoutRestorePoint));
        Assert.Equal(["PCI\\X"], note.LeftOut);
    }

    [Fact]
    public void OnlyMissing_IsKept_AndOffInAnOlderNote()
    {
        new RestartNote("s", Continue: true, [], WithoutRestorePoint: false, OnlyMissing: true).Save(FilePath);
        Assert.True(RestartNote.Load(FilePath)!.OnlyMissing);

        File.WriteAllText(FilePath, "{ \"session\": \"s\", \"continue\": true, \"leftOut\": [], \"withoutRestorePoint\": false }");
        Assert.False(RestartNote.Load(FilePath)!.OnlyMissing);
    }

    /// <summary>Without a click the rest goes in only right after the restart, for the user who clicked it, after a run that allowed it.</summary>
    [Fact]
    public void MayContinue_OnlySoonForTheSameUserAndWhenTheTicksAreKnown()
    {
        var clicked = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var note = new RestartNote("s", Continue: true, [], WithoutRestorePoint: false, clicked, "S-1-5-21-1");
        var hours = TimeSpan.FromHours(2);

        Assert.True(note.MayContinue(clicked.AddMinutes(5), "S-1-5-21-1", hours));
        Assert.False(note.MayContinue(clicked.AddHours(3), "S-1-5-21-1", hours));
        Assert.False(note.MayContinue(clicked.AddMinutes(-5), "S-1-5-21-1", hours));
        Assert.False(note.MayContinue(clicked.AddMinutes(5), "S-1-5-21-2", hours));
        Assert.False(note.MayContinue(clicked.AddMinutes(5), null, hours));
        Assert.False((note with { Continue = false }).MayContinue(clicked.AddMinutes(5), "S-1-5-21-1", hours));
        Assert.False((note with { LeftOut = null }).MayContinue(clicked.AddMinutes(5), "S-1-5-21-1", hours));
        Assert.False((note with { User = null }).MayContinue(clicked.AddMinutes(5), null, hours));
    }

    /// <summary>A broken note must never keep the app from starting: it is like none.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("{ \"session\": ")]
    [InlineData("{}")]
    [InlineData("{ \"session\": null, \"continue\": true, \"leftOut\": null, \"withoutRestorePoint\": false }")]
    public void ABrokenOneIsNone(string content)
    {
        File.WriteAllText(FilePath, content);
        Assert.Null(RestartNote.Load(FilePath));
    }

    [Fact]
    public void NoFileIsNone() => Assert.Null(RestartNote.Load(FilePath));
}
