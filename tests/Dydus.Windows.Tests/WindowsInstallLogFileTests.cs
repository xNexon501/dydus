namespace Dydus.Windows.Tests;

public sealed class WindowsInstallLogFileTests : IDisposable
{
    private const string Before = ">>>  [Device Install (DiInstallDriver) - before.inf]\r\n<<<  [Exit status: FAILURE(0x00000103)]\r\n";
    private const string After = ">>>  [Device Install (DiInstallDriver) - after.inf]\r\n<<<  [Exit status: FAILURE(0x00000103)]\r\n";

    private readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    [Fact]
    public void OnlyWhatWasWrittenSinceThen_AlsoWhileWindowsHasTheFileOpen()
    {
        File.WriteAllText(_path, Before);
        var read = WindowsInstallLogFile.Watch(_path);
        using var windows = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        Assert.Equal("", read());

        windows.Write(System.Text.Encoding.ASCII.GetBytes(After));
        windows.Flush();

        Assert.Equal(After.Trim().ReplaceLineEndings("\n"), read());
    }

    [Fact]
    public void WindowsBeganANewFile_ItIsReadFromTheStart()
    {
        File.WriteAllText(_path, Before + Before + Before);
        var read = WindowsInstallLogFile.Watch(_path);
        File.WriteAllText(_path, After);

        Assert.StartsWith(">>>  [Device Install (DiInstallDriver) - after.inf]", read(), StringComparison.Ordinal);
    }

    [Fact]
    public void NoLog_IsNoError() => Assert.Equal("", WindowsInstallLogFile.Watch(_path + ".missing")());
}
