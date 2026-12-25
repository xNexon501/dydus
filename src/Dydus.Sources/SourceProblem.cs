using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Dydus.Sources.Download;

namespace Dydus.Sources;

/// <summary>
/// Why a source gave nothing, as far as its error tells. WHY not one "connection error": what the user can do about it differs, and
/// most of the time it is nothing of theirs.
/// </summary>
public enum SourceProblem
{
    /// <summary>Its server was not found, did not answer, or stopped in the middle.</summary>
    NoAnswer,

    /// <summary>It answered, but no secure connection came about: a wrong clock, a program in between, a bad certificate.</summary>
    NotSecure,

    /// <summary>It answered that it can't or won't (an HTTP error).</summary>
    ServerError,

    /// <summary>It answered something this version can't read: most likely the maker changed its page or list.</summary>
    Unreadable,

    /// <summary>It asked to slow down.</summary>
    Busy,

    /// <summary>Windows Update only: its service or the access to it is turned off on this PC.</summary>
    TurnedOff,

    /// <summary>None of these: a fault of DYDUŚ, or of this PC (no disk space).</summary>
    Own,
}

public static class SourceProblems
{
    /// <summary>What <paramref name="error"/> says about the source; the innermost cause that is known counts.</summary>
    public static SourceProblem Of(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case SourceBusyException or MicrosoftCatalog.CatalogRequestSkippedException:
                    return SourceProblem.Busy;
                case SourceException { Status: not null } or PackageDownloadException { Status: not null } or HttpRequestException { StatusCode: not null }:
                    return SourceProblem.ServerError;
                case HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } or AuthenticationException:
                    return SourceProblem.NotSecure;
                // WHY before the timeouts: a pattern that takes too long on a page is a TimeoutException too.
                case RegexMatchTimeoutException or JsonException or XmlException or InvalidDataException or FormatException:
                    return SourceProblem.Unreadable;
                case HttpRequestException or HttpIOException or SocketException or TimeoutException or OperationCanceledException:
                    return SourceProblem.NoAnswer;
                case COMException when OfWindowsUpdate(unchecked((uint)e.HResult)) is { } problem:
                    return problem;
                case SourceException or PackageDownloadException when e.InnerException is null:
                    return SourceProblem.Unreadable;
            }
        }

        return SourceProblem.Own;
    }

    /// <summary>
    /// Windows Update's codes (Microsoft Learn, "Windows Update error codes by component"). Null for all others: those are about this PC
    /// (its database, a file, a permission), or the COM object is another one.
    /// </summary>
    private static SourceProblem? OfWindowsUpdate(uint code) => code switch
    {
        0x80070422 or 0x8024002E => SourceProblem.TurnedOff, // the service is disabled; a policy keeps Windows from it
        0x80072F8F => SourceProblem.NotSecure, // a wrong clock, most of the time
        >= 0x80072EE0 and <= 0x80072FFF => SourceProblem.NoAnswer, // WinHTTP: timeout, name not found, no connection
        0x8024402C or 0x80240438 => SourceProblem.NoAnswer, // name not found, endpoint unreachable
        (>= 0x80244016 and <= 0x80244024) or 0x8024402B => SourceProblem.ServerError, // HTTP errors
        _ => null,
    };
}
