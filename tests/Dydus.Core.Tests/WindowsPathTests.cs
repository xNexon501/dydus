using Dydus.Core;

namespace Dydus.Core.Tests;

public sealed class WindowsPathTests
{
    [Theory]
    [InlineData(@"C:\Windows\INF\oem1.inf", "oem1.inf")]
    [InlineData(@"oem1.inf", "oem1.inf")]
    [InlineData(@"pkg/drivers\Netwtw.sys", "Netwtw.sys")]
    [InlineData(@"C:oem1.inf", "oem1.inf")]
    [InlineData(@"pkg\", "")]
    [InlineData("", "")]
    public void FileName_UsesWindowsSeparators(string path, string expected) =>
        Assert.Equal(expected, WindowsPath.FileName(path));

    [Theory]
    [InlineData(@"pkg\netwtw.inf", "pkg")]
    [InlineData(@"a\b\netwtw.inf", @"a\b")]
    [InlineData(@"a/b\netwtw.inf", @"a\b")]
    [InlineData(@"a\\netwtw.inf", "a")]
    [InlineData("netwtw.inf", "")]
    [InlineData("", "")]
    public void DirectoryName_UsesWindowsSeparators(string path, string expected) =>
        Assert.Equal(expected, WindowsPath.DirectoryName(path));

    [Theory]
    [InlineData("pkg", "drivers", @"pkg\drivers")]
    [InlineData(@"pkg\", "drivers", @"pkg\drivers")]
    [InlineData("pkg/", "drivers", "pkg/drivers")]
    [InlineData("", "drivers", "drivers")]
    [InlineData("pkg", "", "pkg")]
    [InlineData("pkg", @"\evil.sys", @"\evil.sys")]
    [InlineData("pkg", "/evil.sys", "/evil.sys")]
    [InlineData("pkg", @"C:\evil.sys", @"C:\evil.sys")]
    [InlineData("pkg", "C:evil.sys", "C:evil.sys")]
    public void Combine_FollowsWindowsRules(string first, string second, string expected) =>
        Assert.Equal(expected, WindowsPath.Combine(first, second));

    [Theory]
    [InlineData(@"C:\Program Files\DYDUŚ\dydus-notifier.exe", true)]
    [InlineData("c:/tools/x.exe", true)]
    [InlineData(@"\\server\share\x.exe", true)]
    [InlineData(@"\\?\C:\x.exe", true)]
    [InlineData("C:x.exe", false)]
    [InlineData(@"\x.exe", false)]
    [InlineData(@"tools\x.exe", false)]
    [InlineData("C:", false)]
    [InlineData("", false)]
    public void IsFullyQualified_FollowsWindowsRules(string path, bool expected)
    {
        Assert.Equal(expected, WindowsPath.IsFullyQualified(path));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Path.IsPathFullyQualified(path), WindowsPath.IsFullyQualified(path));
        }
    }

    /// <summary>The cases above give what <see cref="Path"/> gives on Windows, so Core behaves the same there.</summary>
    [Theory]
    [InlineData(@"C:\Windows\INF\oem1.inf", false)]
    [InlineData("C:oem1.inf", false)]
    [InlineData(@"pkg\netwtw.inf", true)]
    [InlineData(@"a/b\netwtw.inf", true)]
    [InlineData(@"a\\netwtw.inf", true)]
    [InlineData("netwtw.inf", true)]
    public void MatchesSystemPath_OnWindows(string path, bool relative)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "System.IO.Path uses Windows rules only on Windows.");

        Assert.Equal(Path.GetFileName(path), WindowsPath.FileName(path));
        if (relative)
        {
            Assert.Equal(Path.GetDirectoryName(path), WindowsPath.DirectoryName(path));
        }

        foreach (string second in (string[])["drivers", @"\evil.sys", "/evil.sys", @"C:\evil.sys", "C:evil.sys", ""])
        {
            Assert.Equal(Path.Combine(path, second), WindowsPath.Combine(path, second));
        }
    }
}
