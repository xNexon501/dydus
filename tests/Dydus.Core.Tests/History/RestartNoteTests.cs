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
