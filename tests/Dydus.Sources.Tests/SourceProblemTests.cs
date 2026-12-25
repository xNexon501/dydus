using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dydus.Sources.Download;

namespace Dydus.Sources.Tests;

public class SourceProblemTests
{
    private static SourceException Wrapped(Exception inner) => new("request failed", inner);

    [Fact]
    public void NoAnswer_WhateverStoppedTheRequest()
    {
        Exception[] errors =
        [
            new HttpRequestException(HttpRequestError.NameResolutionError, "No such host is known."),
            new HttpRequestException(HttpRequestError.ConnectionError, "refused", new SocketException(10061)),
            new HttpIOException(HttpRequestError.ResponseEnded, "ended"),
            new TaskCanceledException("timeout"),
            new TimeoutException(),
            new IOException("connection reset", new SocketException(10054)),
        ];

        Assert.All(errors, e => Assert.Equal(SourceProblem.NoAnswer, SourceProblems.Of(Wrapped(e))));

        // As the PC makers' catalogs report it: a download that failed inside a source.
        Assert.Equal(SourceProblem.NoAnswer, SourceProblems.Of(Wrapped(new PackageDownloadException("Download failed", errors[1]))));
    }

    [Fact]
    public void NotSecure_IsNotNoAnswer()
    {
        var tls = new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established", new AuthenticationException("NotTimeValid"));

        Assert.Equal(SourceProblem.NotSecure, SourceProblems.Of(Wrapped(tls)));
        Assert.Equal(SourceProblem.NotSecure, SourceProblems.Of(new AuthenticationException()));
    }

    [Fact]
    public void ServerError_WhenItAnsweredWithOne()
    {
        Assert.Equal(SourceProblem.ServerError, SourceProblems.Of(new SourceException("Dell answered 503") { Status = HttpStatusCode.ServiceUnavailable }));
        Assert.Equal(SourceProblem.ServerError, SourceProblems.Of(Wrapped(new PackageDownloadException("HTTP 404") { Status = HttpStatusCode.NotFound })));
    }

    [Fact]
    public void Unreadable_WhenTheAnswerIsNotWhatItWas()
    {
        Assert.Equal(SourceProblem.Unreadable, SourceProblems.Of(new SourceException("AMD version.json is not an object.")));
        Assert.Equal(SourceProblem.Unreadable, SourceProblems.Of(Wrapped(new JsonException())));
        Assert.Equal(SourceProblem.Unreadable, SourceProblems.Of(Wrapped(new InvalidDataException())));
        Assert.Equal(SourceProblem.Unreadable, SourceProblems.Of(new RegexMatchTimeoutException()));
        Assert.Equal(SourceProblem.Unreadable, SourceProblems.Of(Wrapped(new PackageDownloadException("The hash does not match."))));
    }

    [Theory]
    [InlineData(0x80070422, SourceProblem.TurnedOff)] // the service is disabled
    [InlineData(0x8024002E, SourceProblem.TurnedOff)] // a policy keeps Windows from it
    [InlineData(0x8024402C, SourceProblem.NoAnswer)]
    [InlineData(0x80240438, SourceProblem.NoAnswer)]
    [InlineData(0x80072EE2, SourceProblem.NoAnswer)]
    [InlineData(0x80072F8F, SourceProblem.NotSecure)]
    [InlineData(0x80244022, SourceProblem.ServerError)]
    [InlineData(0x80248007, SourceProblem.Own)] // Windows Update's own database
    [InlineData(0x80070005, SourceProblem.Own)]
    public void WindowsUpdate_SaysWhetherItIsTurnedOff(uint code, SourceProblem expected) =>
        Assert.Equal(expected, SourceProblems.Of(Wrapped(Marshal.GetExceptionForHR(unchecked((int)code))!)));

    [Fact]
    public void Busy_AndErrorsOfOurOwn()
    {
        Assert.Equal(SourceProblem.Busy, SourceProblems.Of(new SourceBusyException("slow down")));
        Assert.Equal(SourceProblem.Own, SourceProblems.Of(new InvalidOperationException()));
        Assert.Equal(SourceProblem.Own, SourceProblems.Of(new IOException("There is not enough space on the disk.")));
        Assert.Equal(SourceProblem.Own, SourceProblems.Of(Wrapped(new InvalidOperationException())));
    }
}
