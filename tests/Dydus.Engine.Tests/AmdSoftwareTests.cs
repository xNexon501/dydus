namespace Dydus.Engine.Tests;

/// <summary>What is cleaned up after AMD Software: only what is surely its own.</summary>
public sealed class AmdSoftwareTests : IDisposable
{
    private const string Program = @"C:\Program Files\AMD\CNext\CNext\cncmd.exe";

    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static string Task(string actions) =>
        $"""<?xml version="1.0" encoding="UTF-16"?><Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><Triggers /><Actions Context="Author">{actions}</Actions></Task>""";

    [Theory]
    [InlineData($"<Exec><Command>\"{Program}\"</Command><Arguments>startwithdelay</Arguments></Exec>", true)]
    [InlineData(@"<Exec><Command>c:\program files\amd\cnext\cnext\CNCMD.exe</Command></Exec>", true)]
    [InlineData(@"<Exec><Command>""C:\Program Files\AMD\CNext\CNext\\cncmd.exe""</Command></Exec>", true)]
    [InlineData(@"<Exec><Command>C:\Tools\cncmd.exe</Command></Exec>", false)]
    [InlineData($"<Exec><Command>{Program}</Command></Exec><Exec><Command>C:\\Tools\\other.exe</Command></Exec>", false)]
    [InlineData("<ComHandler><ClassId>{00000000-0000-0000-0000-000000000000}</ClassId></ComHandler>", false)]
    [InlineData("", false)]
    public void ATask_IsTheApps_OnlyWhenItStartsItsProgramAndNothingElse(string actions, bool expected) =>
        Assert.Equal(expected, AmdSoftware.StartsOnly(Task(actions), Program));

    [Fact]
    public void ATaskWithADtd_IsNotRead() =>
        Assert.Throws<System.Xml.XmlException>(() => AmdSoftware.StartsOnly("<!DOCTYPE Task [<!ENTITY a \"b\">]><Task />", Program));

    [Fact]
    public void OnlyEmptyFolders_AreDeleted()
    {
        string empty = Path.Combine(_dir, "empty"), used = Path.Combine(_dir, "used");
        Directory.CreateDirectory(Path.Combine(empty, "CNext", "deep"));
        Directory.CreateDirectory(Path.Combine(used, "CNext"));
        Directory.CreateDirectory(Path.Combine(used, "also empty"));
        File.WriteAllText(Path.Combine(used, "CNext", "someone's.txt"), "x");

        AmdSoftware.DeleteEmpty(new DirectoryInfo(empty));
        AmdSoftware.DeleteEmpty(new DirectoryInfo(used));
        AmdSoftware.DeleteEmpty(new DirectoryInfo(Path.Combine(_dir, "never there")));

        Assert.False(Directory.Exists(empty));
        Assert.Equal(["CNext"], new DirectoryInfo(used).GetDirectories().Select(d => d.Name));
        Assert.True(File.Exists(Path.Combine(used, "CNext", "someone's.txt")));
    }
}
