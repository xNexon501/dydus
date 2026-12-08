using System.Xml.Linq;
using Dydus.Core.DriverPackages;

namespace Dydus.Core.Tests.DriverPackages;

public sealed class SystemUnpackTaskTests
{
    private static readonly XNamespace _ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private const string Program = @"C:\ProgramData\Dydus\work\abc\AMD_Chipset_Drivers.exe";
    private const string Work = @"C:\ProgramData\Dydus\work\abc";

    [Fact]
    public void BuildXml_RunsTheProgramOnceAsLocalSystem()
    {
        var task = XElement.Parse(SystemUnpackTask.BuildXml(Program, ["/a", "/s", @"/vTARGETDIR=C:\ProgramData\Dydus\work\abc\admin"], Work));

        var principal = task.Element(_ns + "Principals")!.Element(_ns + "Principal")!;
        Assert.Equal("S-1-5-18", principal.Element(_ns + "UserId")!.Value);
        Assert.Null(task.Element(_ns + "Triggers"));
        var exec = Assert.Single(task.Element(_ns + "Actions")!.Elements(_ns + "Exec"));
        Assert.Equal(Program, exec.Element(_ns + "Command")!.Value);
        Assert.Equal(@"/a /s /vTARGETDIR=C:\ProgramData\Dydus\work\abc\admin", exec.Element(_ns + "Arguments")!.Value);
        Assert.Equal(Work, exec.Element(_ns + "WorkingDirectory")!.Value);
        Assert.Equal(@"\Dydus\Unpack driver package", task.Element(_ns + "RegistrationInfo")!.Element(_ns + "URI")!.Value);
        Assert.Equal("PT30M", task.Element(_ns + "Settings")!.Element(_ns + "ExecutionTimeLimit")!.Value);
    }

    [Theory]
    [InlineData(@"/vTARGETDIR=C:\Program Files\x")]
    [InlineData("/v\"x\"")]
    [InlineData("/a\t")]
    [InlineData("/a\n/b")]
    [InlineData("")]
    public void BuildXml_ArgumentThatNeedsQuoting_IsRefused(string argument)
    {
        Assert.Throws<ArgumentException>(() => SystemUnpackTask.BuildXml(Program, ["/a", argument], Work));
    }

    [Theory]
    [InlineData(@"AMD_Chipset_Drivers.exe", Work)]
    [InlineData(Program, @"work\abc")]
    [InlineData(@"C:\x\a""b.exe", Work)]
    public void BuildXml_PathNotFull_IsRefused(string program, string work)
    {
        Assert.Throws<ArgumentException>(() => SystemUnpackTask.BuildXml(program, ["/a"], work));
    }
}
