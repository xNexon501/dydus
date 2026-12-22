namespace Dydus.Engine.Tests;

public sealed class AmdBugReportToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;
    private readonly string _program;
    private readonly string _menu;
    private readonly string _shortcut;
    private readonly string _backup;

    public AmdBugReportToolTests()
    {
        _program = Path.Combine(_dir, "AMDBugReportTool.exe");
        _menu = Directory.CreateDirectory(Path.Combine(_dir, "menu")).FullName;
        _shortcut = Path.Combine(_menu, "AMD Bug Report Tool.lnk");
        _backup = Directory.CreateDirectory(Path.Combine(_dir, "backup")).FullName;
        File.WriteAllText(_program, "program");
        File.WriteAllText(_shortcut, "shortcut");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static void Signed(string path) => Assert.True(File.Exists(path));

    private static void NotSigned(string path) => throw new IOException("not signed");

    [Fact]
    public void Remove_ThenRestore_LeavesEverythingAsItWas()
    {
        AmdBugReportTool.Remove(_program, _menu, _backup, Signed);

        Assert.False(File.Exists(_program));
        Assert.False(Directory.Exists(_menu));

        AmdBugReportTool.Restore(_program, _menu, _backup, Signed);

        Assert.Equal(("program", "shortcut"), (File.ReadAllText(_program), File.ReadAllText(_shortcut)));
    }

    [Fact]
    public void Remove_NotSigned_TouchesNothing()
    {
        Assert.Throws<IOException>(() => AmdBugReportTool.Remove(_program, _menu, _backup, NotSigned));

        Assert.True(File.Exists(_program) && File.Exists(_shortcut));
    }

    [Fact]
    public void Remove_Running_TouchesNothing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Elsewhere an open file can be deleted.");
        using (new FileStream(_program, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<IOException>(() => AmdBugReportTool.Remove(_program, _menu, _backup, Signed));
        }

        Assert.True(File.Exists(_program) && File.Exists(_shortcut));
    }

    [Fact]
    public void Remove_KeepsAFolderWithSomethingElseInIt()
    {
        File.WriteAllText(Path.Combine(_menu, "other.txt"), "");

        AmdBugReportTool.Remove(_program, _menu, _backup, Signed);

        Assert.Equal(["other.txt"], Directory.GetFiles(_menu).Select(Path.GetFileName));
    }

    [Fact]
    public void Restore_NotSigned_PutsNothingBack()
    {
        AmdBugReportTool.Remove(_program, _menu, _backup, Signed);

        Assert.Throws<IOException>(() => AmdBugReportTool.Restore(_program, _menu, _backup, NotSigned));

        Assert.False(File.Exists(_program));
    }

    [Fact]
    public void Restore_LeavesAProgramThatIsBackAlready()
    {
        AmdBugReportTool.Remove(_program, _menu, _backup, Signed);
        File.WriteAllText(_program, "newer");

        AmdBugReportTool.Restore(_program, _menu, _backup, Signed);

        Assert.Equal("newer", File.ReadAllText(_program));
    }
}
