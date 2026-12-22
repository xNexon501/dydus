using Dydus.Core.Gpu;

namespace Dydus.Engine.Tests;

public sealed class PartAutostartTests
{
    private const string Folder = @"C:\Windows\System32\AMD\ANR";

    [Theory]
    [InlineData("\"C:\\Windows\\system32\\AMD\\ANR\\AMDNoiseSuppression.exe\"", true)]
    [InlineData("\"C:\\Windows\\system32\\AMD\\ANR\\AMDNoiseSuppression.exe\" -min", true)]
    [InlineData(@"C:\Windows\System32\AMD\ANR\AMDNoiseSuppression.exe", true)]
    [InlineData(@"C:\Windows\System32\AMD\ANR\..\..\cmd.exe", false)]
    [InlineData("\"C:\\Windows\\System32\\cmd.exe\" /c C:\\Windows\\System32\\AMD\\ANR\\x.exe", false)]
    [InlineData(@"C:\Windows\System32\AMD\ANRX\a.exe", false)]
    [InlineData(@"AMD\ANR\a.exe", false)]
    [InlineData("\"C:\\Windows", false)]
    [InlineData("", false)]
    public void ProgramOf_OnlyAProgramInThePartsFolder(string command, bool ours)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths");
        Assert.Equal(ours, PartAutostart.ProgramOf(command, Folder) is not null);
    }

    /// <summary>Any program of the user can write the value, and none of these may stop the option.</summary>
    [Fact]
    public void ProgramOf_ACommandMadeToCauseTrouble_IsNotOurs()
    {
        Assert.Null(PartAutostart.ProgramOf("C:\\Windows\\System32\\AMD\\ANR\\a" + '\0' + "b.exe", Folder));
        Assert.Null(PartAutostart.ProgramOf("\"C:\\Windows\\System32\\AMD\\ANR\\a.exe\" " + new string('x', 70_000), Folder));
    }

    [Theory]
    [InlineData("S-1-5-21-2162082263-3044275727-6490043-1000", true)]
    [InlineData("S-1-12-1-1111111111-2222222222-3333333333-444444444", true)]
    [InlineData("S-1-5-21-2162082263-3044275727-6490043-1000_Classes", false)]
    [InlineData("S-1-5-18", false)]
    [InlineData(".DEFAULT", false)]
    [InlineData(@"S-1-5-21-1-2-3-4\Software", false)]
    public void IsUser_OnlyAPersonsHive(string sid, bool user) => Assert.Equal(user, PartAutostart.IsUser(sid));

    [Fact]
    public void Entries_SurviveTheFile()
    {
        PartAutostartEntry[] entries = [new("S-1-5-21-1-2-3-1000", "\"C:\\a.exe\"", [2, 0, 0]), new("S-1-5-21-1-2-3-1001", "b", null)];

        var read = PartAutostart.Deserialize(PartAutostart.Serialize(entries));

        Assert.Equal(entries.Select(e => (e.Sid, e.Command)), read.Select(e => (e.Sid, e.Command)));
        Assert.Equal([2, 0, 0], read[0].Approved);
        Assert.Null(read[1].Approved);
    }

    [Fact]
    public void Deserialize_LeavesOutAnEntryWithoutItsFields() => Assert.Empty(PartAutostart.Deserialize("""[{"Sid":null,"Command":"x"},{"Sid":"S-1-5-21-1-2-3-4"}]"""));

    [Fact]
    public void FolderOf_OnlyThePartsThatLeaveOne() =>
        Assert.Equal([GpuOption.CrashDefenderOff, GpuOption.NoiseSuppressionOff], AmdPart.All.Where(p => PartAutostart.FolderOf(p) is not null).Select(p => p.Option));
}
