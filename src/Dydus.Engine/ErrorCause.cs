using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Dydus.Core;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources;
using Dydus.Sources.Download;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>The likely reason of an error, as far as it can be told. The app has a sentence for each, with what helps.</summary>
public enum ErrorCause
{
    /// <summary>Nothing known: the exact error is all there is.</summary>
    Unknown,
    DiskFull,

    /// <summary>Another program has the file open.</summary>
    InUse,
    NoAccess,

    /// <summary>A file, a folder or a drive is not there (any more).</summary>
    Gone,

    /// <summary>A file that can't be read: damaged, or in another format than expected.</summary>
    BadFile,

    /// <summary>A package that failed the check of its signature or content.</summary>
    NotTrusted,
    NoAnswer,
    NotSecure,
    ServerError,
    Unreadable,
    Busy,
    TurnedOff,

    /// <summary>Windows refused the step; its code says why.</summary>
    Windows,
}

/// <param name="Source">Its name, as in the results.</param>
/// <param name="Devices">How many devices it could not be asked about; 0 when it gave nothing at all.</param>
public sealed record SourceFailure(string Source, SourceProblem Problem, int Devices = 0)
{
    /// <summary>WHY next to the problem: a full disk or an unpack task that Windows refused is not the source's fault.</summary>
    public ErrorCause Cause { get; init; } = ErrorCauses.Of(Problem);

    /// <summary>The exact error, to copy and look up.</summary>
    public string Technical { get; init; } = "";
}

public static class ErrorCauses
{
    public static ErrorCause Of(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return OfChain(error) ?? ErrorCause.Unknown;
    }

    private static ErrorCause? OfChain(Exception error)
    {
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            if (OfOne(e) is { } cause)
            {
                return cause;
            }
        }

        return null;
    }

    /// <summary>The same reason for a source that gave nothing.</summary>
    public static ErrorCause Of(SourceProblem problem) => problem switch
    {
        SourceProblem.NoAnswer => ErrorCause.NoAnswer,
        SourceProblem.NotSecure => ErrorCause.NotSecure,
        SourceProblem.ServerError => ErrorCause.ServerError,
        SourceProblem.Unreadable => ErrorCause.Unreadable,
        SourceProblem.Busy => ErrorCause.Busy,
        SourceProblem.TurnedOff => ErrorCause.TurnedOff,
        _ => ErrorCause.Unknown,
    };

    private static ErrorCause? OfOne(Exception e) => e switch
    {
        PackageVerificationException => ErrorCause.NotTrusted,
        PackageDownloadException when e.Message.Contains("Not enough free disk space", StringComparison.Ordinal) => ErrorCause.DiskFull,

        // WHY not by their text alone: a source wraps errors of this PC too (a full disk, a refused task).
        SourceException or PackageDownloadException when e.InnerException is not null and not HttpRequestException && OfChain(e.InnerException) is { } inner => inner,
        SourceException or PackageDownloadException or HttpRequestException =>
            SourceProblems.Of(e) is var problem and not SourceProblem.Own ? Of(problem) : null,
        FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException => ErrorCause.Gone,
        UnauthorizedAccessException or SecurityException => ErrorCause.NoAccess,
        InvalidDataException or JsonException or XmlException or InfFormatException or EndOfStreamException => ErrorCause.BadFile,
        Win32Exception w => OfCode(w.NativeErrorCode) ?? ErrorCause.Windows,

        // WHY only these: an IOException carries Windows' code in the lower half when Windows is where it came from (facility 7).
        IOException when (e.HResult & 0xFFFF0000) == 0x80070000 => OfCode(e.HResult & 0xFFFF),
        COMException => OfCode((e.HResult & 0xFFFF0000) == 0x80070000 ? e.HResult & 0xFFFF : 0) ?? ErrorCause.Windows,
        _ => null,
    };

    /// <summary>Windows' own codes (winerror.h).</summary>
    private static ErrorCause? OfCode(int code) => code switch
    {
        39 or 112 => ErrorCause.DiskFull, // ERROR_HANDLE_DISK_FULL, ERROR_DISK_FULL
        32 or 33 => ErrorCause.InUse, // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
        5 => ErrorCause.NoAccess, // ERROR_ACCESS_DENIED
        2 or 3 or 15 or 21 or 1167 => ErrorCause.Gone, // file, path, drive not found; not ready; device not connected
        _ => null,
    };
}

/// <summary>An error as text to copy: into a search, a question to somebody or an AI, a bug report.</summary>
public static partial class ErrorDetails
{
    private static readonly TimeSpan _regexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>"C:\Users\Jan Kowalski", not Windows' own "C:\Users\Public".</summary>
    [GeneratedRegex(@"[A-Za-z]:\\Users\\(?!Public\b|Default\b)[^\\/:*?""<>|\r\n]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex ProfileFolder();

    /// <summary>Each error of the chain on a line of its own, with its code when it has one that means something.</summary>
    public static string Of(Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var text = new StringBuilder();
        string? last = null;
        for (Exception? e = error; e is not null; e = e.InnerException)
        {
            // WHY not twice: an outer error often only repeats the text of the inner one.
            if (last is not null && last.Contains(e.Message, StringComparison.Ordinal) && Code(e).Length == 0)
            {
                continue;
            }

            text.Append(text.Length == 0 ? "" : "\n").Append(NameOf(e)).Append(e.Message.Trim());
            last = e.Message;
        }

        return WithoutUser(text.ToString());
    }

    /// <summary>WHY none for our own kinds of errors: nobody finds anything about a "SourceException", and the message says it all.</summary>
    private static string NameOf(Exception e) => e.GetType().Namespace?.StartsWith("Dydus", StringComparison.Ordinal) == true ? "" : $"{e.GetType().Name}{Code(e)}: ";

    private static string Code(Exception e) => e switch
    {
        Win32Exception w => $" ({w.NativeErrorCode}, 0x{w.NativeErrorCode:X8})",
        COMException => $" (0x{e.HResult:X8})",
        IOException or UnauthorizedAccessException when (e.HResult & 0xFFFF0000) == 0x80070000 => $" (0x{e.HResult:X8})",
        _ => "",
    };

    /// <summary>The whole text for the clipboard: which program on which Windows, what did not work, and the exact error.</summary>
    /// <param name="what">What did not work, as the app says it.</param>
    public static string ForClipboard(SystemInfo system, string what, string technical)
    {
        ArgumentNullException.ThrowIfNull(system);
        string revision = system.OsRevision is { } r ? $".{r}" : "";
        return WithoutUser($"DYDUŚ {ProductInfo.Version}, {system.OsName} {system.OsDisplayVersion} (build {system.OsBuild}{revision})\n{what}\n{technical}");
    }

    /// <summary>WHY: the text is made to be pasted somewhere public, and the folder of the user's profile often is their name.</summary>
    internal static string WithoutUser(string text, string? profile = null)
    {
        profile ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // WHY the pattern too: DYDUŚ can run as another user (an administrator's password was typed), whose profile this one then is.
        // WHY only up to a separator: "C:\Users\Jan" is not the start of "C:\Users\Janusz".
        string clean = profile.Length > 3 ? Regex.Replace(text, Regex.Escape(profile) + @"(?=[\\/""']|$)", "%USERPROFILE%", RegexOptions.IgnoreCase | RegexOptions.Multiline, _regexTimeout) : text;
        return ProfileFolder().Replace(clean, "%USERPROFILE%");
    }
}
