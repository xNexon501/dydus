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

/// <param name="Source">Its name, as in the results.</param>
/// <param name="Devices">How many devices it could not be asked about; 0 when it gave nothing at all.</param>
public sealed record SourceFailure(string Source, SourceProblem Problem, int Devices = 0)
{
    /// <summary>The exact error, to copy and look up.</summary>
    public string Technical { get; init; } = "";
}

public static class SourceProblems
{
    /// <summary>ERROR_SERVICE_DISABLED: the Windows Update service is disabled.</summary>
    private const int ServiceDisabled = unchecked((int)0x80070422);

    /// <summary>WU_E_WU_DISABLED: access to Windows Update is turned off by a policy.</summary>
    private const int DisabledByPolicy = unchecked((int)0x8024002E);

    /// <summary>What <paramref name="error"/> says about the source; the innermost cause that is known counts.</summary>
    public static SourceProblem Of(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case SourceBusyException:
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
                case COMException { HResult: ServiceDisabled or DisabledByPolicy }:
                    return SourceProblem.TurnedOff;

                // WHY no answer: the only COM object among the sources is Windows Update.
                case COMException:
                    return SourceProblem.NoAnswer;
                case SourceException or PackageDownloadException when e.InnerException is null:
                    return SourceProblem.Unreadable;
            }
        }

        return SourceProblem.Own;
    }
}
