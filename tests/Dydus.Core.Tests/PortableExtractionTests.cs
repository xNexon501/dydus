using Dydus.Core;

namespace Dydus.Core.Tests;

public sealed class PortableExtractionTests
{
    private const string Temp = @"C:\Users\me\AppData\Local\Temp\.net";

    [Fact]
    public void Locate_SingleFile_IsTheHostsLayout()
    {
        var here = PortableExtraction.Locate($@"{Temp}\Dydus-0.1.0-portable\39hwWUfbvJFJ\", @"C:\Users\me\Downloads\Dydus-0.1.0-portable.exe");

        Assert.Equal(new PortableExtraction(Temp, $@"{Temp}\Dydus-0.1.0-portable", $@"{Temp}\Dydus-0.1.0-portable\39hwWUfbvJFJ"), here);
    }

    [Fact]
    public void Locate_ExeAtADriveRoot() =>
        Assert.NotNull(PortableExtraction.Locate($@"{Temp}\Dydus\abc\", @"D:\Dydus.exe"));

    [Fact]
    public void Locate_NameCaseIgnored() =>
        Assert.NotNull(PortableExtraction.Locate($@"{Temp}\DYDUS\abc\", @"D:\tools\dydus.EXE"));

    [Theory]
    [InlineData(@"C:\Program Files\Dydus\", @"C:\Program Files\Dydus\Dydus.exe")]
    [InlineData(@"C:\Program Files\Dydus", @"C:\Program Files\Dydus\Dydus.exe")]
    [InlineData(@"D:\src\Dydus.App\bin\", @"D:\src\Dydus.App\bin\Dydus.exe")]
    public void Locate_FolderApp_IsNotPortable(string baseDirectory, string processPath) =>
        Assert.Null(PortableExtraction.Locate(baseDirectory, processPath));

    [Theory]
    [InlineData(@"C:\Temp\.net\Other\abc\", @"D:\Dydus.exe")]
    [InlineData(@"C:\abc\", @"D:\Dydus.exe")]
    [InlineData(@"C:\Dydus\abc\", @"D:\Dydus.exe")]
    [InlineData(@"C:\Temp\.net\Dydus\abc\", null)]
    [InlineData(@"C:\Temp\.net\Dydus\abc\", "Dydus.exe")]
    public void Locate_NotTheHostsLayout_IsNull(string baseDirectory, string? processPath) =>
        Assert.Null(PortableExtraction.Locate(baseDirectory, processPath));

    [Theory]
    [InlineData("Dydus", true)]
    [InlineData("dydus", true)]
    [InlineData("Dydus-0.1.0-portable", true)]
    [InlineData("Dydus-1.2.3-beta.1-portable", true)]
    [InlineData("my-copy", false)]
    [InlineData("setup", false)]
    [InlineData("Dydus-portable", false)]
    [InlineData("Dydus-0.1.0", false)]
    [InlineData("DriverLift", false)]
    [InlineData("Dydus-0.1.0-setup", false)]
    public void IsAppFolder_OnlyDydusNames(string name, bool expected) =>
        Assert.Equal(expected, PortableExtraction.IsAppFolder(name));
}
