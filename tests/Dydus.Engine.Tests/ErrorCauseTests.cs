using System.ComponentModel;
using System.Runtime.InteropServices;
using Dydus.Core.Hardware;
using Dydus.Sources;
using Dydus.Sources.Download;
using Dydus.Windows.Trust;

namespace Dydus.Engine.Tests;

public class ErrorCauseTests
{
    private static IOException Io(int code) => new("text from Windows", unchecked((int)0x80070000) | code);

    [Theory]
    [InlineData(112, ErrorCause.DiskFull)]
    [InlineData(32, ErrorCause.InUse)]
    [InlineData(5, ErrorCause.NoAccess)]
    [InlineData(21, ErrorCause.Gone)] // a USB stick that was pulled out
    [InlineData(1167, ErrorCause.Gone)]
    public void WindowsCodes_AreReadFromEveryKindOfError(int code, ErrorCause expected)
    {
        Assert.Equal(expected, ErrorCauses.Of(Io(code)));
        Assert.Equal(expected, ErrorCauses.Of(new Win32Exception(code)));
        Assert.Equal(expected, ErrorCauses.Of(new InvalidOperationException("wrapped", Io(code))));
    }

    [Fact]
    public void KindsOfErrors()
    {
        Assert.Equal(ErrorCause.NoAccess, ErrorCauses.Of(new UnauthorizedAccessException()));
        Assert.Equal(ErrorCause.Gone, ErrorCauses.Of(new DirectoryNotFoundException()));
        Assert.Equal(ErrorCause.BadFile, ErrorCauses.Of(new InvalidDataException()));
        Assert.Equal(ErrorCause.NotTrusted, ErrorCauses.Of(new PackageVerificationException("not signed")));
        Assert.Equal(ErrorCause.Windows, ErrorCauses.Of(new Win32Exception(unchecked((int)0xE0000203))));
        Assert.Equal(ErrorCause.Windows, ErrorCauses.Of(Marshal.GetExceptionForHR(unchecked((int)0x80041010))!));
        Assert.Equal(ErrorCause.Unknown, ErrorCauses.Of(new InvalidOperationException("surprise")));
        Assert.Equal(ErrorCause.Unknown, ErrorCauses.Of(new IOException("no code")));
    }

    [Fact]
    public void Downloads_SayWhoseFaultItIs()
    {
        var noHost = new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known.");

        Assert.Equal(ErrorCause.NoAnswer, ErrorCauses.Of(new PackageDownloadException("Download failed", noHost)));
        Assert.Equal(ErrorCause.ServerError, ErrorCauses.Of(new PackageDownloadException("HTTP 404") { Status = System.Net.HttpStatusCode.NotFound }));
        Assert.Equal(ErrorCause.Busy, ErrorCauses.Of(new SourceBusyException("slow down")));
        Assert.Equal(ErrorCause.DiskFull, ErrorCauses.Of(new PackageDownloadException("Not enough free disk space for x.exe")));
        Assert.Equal(ErrorCause.DiskFull, ErrorCauses.Of(new SourceException("catalog", Io(112))));
        Assert.Equal(ErrorCause.DiskFull, ErrorCauses.Of(new SourceException("catalog", new PackageDownloadException("Not enough free disk space for x.cab"))));
        Assert.Equal(ErrorCause.NotTrusted, ErrorCauses.Of(new SourceException("x.cab", new PackageVerificationException("not signed"))));
        Assert.Equal(ErrorCause.Unreadable, ErrorCauses.Of(new SourceException("The list has another format.")));
        Assert.Equal(ErrorCause.Windows, ErrorCauses.Of(new SourceException("search failed", Marshal.GetExceptionForHR(unchecked((int)0x80248007))!)));
        Assert.Equal(ErrorCause.NoAccess, ErrorCauses.Of(new SourceException("search failed", new UnauthorizedAccessException())));
    }

    [Fact]
    public void Details_HaveEveryErrorOnceWithItsCode()
    {
        var error = new SourceException("Dell failed", new HttpRequestException("No such host is known.", new Win32Exception(11001, "No such host is known.")));

        Assert.Equal(
            "SourceException: Dell failed\nHttpRequestException: No such host is known.\nWin32Exception (11001, 0x00002AF9): No such host is known.",
            ErrorDetails.Of(error));
        Assert.Equal("IOException (0x80070070): text from Windows", ErrorDetails.Of(Io(112)));
        Assert.Equal("SourceException: list: broken", ErrorDetails.Of(new SourceException("list: broken", new InvalidDataException("broken"))));
    }

    [Fact]
    public void Clipboard_NamesVersionsButNotTheUser()
    {
        var system = new SystemInfo { OsVersion = "10.0.26300", OsBuild = 26300, OsRevision = 10075, OsDisplayVersion = "26H2", Architecture = "X64" };

        string text = ErrorDetails.ForClipboard(system, "The report could not be saved.", "IOException: disk");

        Assert.StartsWith("DYDUŚ ", text, StringComparison.Ordinal);
        Assert.EndsWith("Windows 11 26H2 (build 26300.10075)\nThe report could not be saved.\nIOException: disk", text, StringComparison.Ordinal);
        Assert.Equal(@"'%USERPROFILE%\a b\x.txt', C:\Users\Public\y", ErrorDetails.WithoutUser(@"'D:\Users\Anna Nowak\a b\x.txt', C:\Users\Public\y", @"C:\Users\admin"));
        Assert.Equal(@"%USERPROFILE%\x", ErrorDetails.WithoutUser(@"C:\Users\Janusz\x", @"C:\Users\Jan"));
        Assert.Equal(@"%USERPROFILE%\Desktop\x.txt is gone", ErrorDetails.WithoutUser(@"c:\users\jan kowalski\Desktop\x.txt is gone", @"C:\Users\Jan Kowalski"));
    }
}
