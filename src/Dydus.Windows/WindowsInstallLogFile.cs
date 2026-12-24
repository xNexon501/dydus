using System.Text;
using Dydus.Core.Logging;

namespace Dydus.Windows;

/// <summary>Windows' own device install log, <c>%windir%\INF\setupapi.dev.log</c> (Microsoft Learn, "SetupAPI Text Logs").</summary>
public static class WindowsInstallLogFile
{
    /// <summary>WHY a limit: a graphics card's setup writes a lot, and only the end of it is of use.</summary>
    private const int MaxBytes = 4 * 1024 * 1024;

    private static string FilePath => Path.Combine(DriverStore.InfFolder, "setupapi.dev.log");

    /// <summary>
    /// Remembers where the log ends now. The returned call reads what Windows wrote after that and picks what went wrong
    /// (<see cref="WindowsInstallLog.Pick"/>); empty when there is nothing or the log can't be read. WHY by position and not by
    /// the times in it: they are local times, and the clock can change.
    /// </summary>
    public static Func<string> Watch() => Watch(FilePath);

    internal static Func<string> Watch(string path)
    {
        long from = Length(path);
        return () => Read(path, from);
    }

    private static long Length(string path)
    {
        try
        {
            return new FileInfo(path) is { Exists: true } file ? file.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static string Read(string path, long from)
    {
        try
        {
            // WHY shared like this: Windows goes on writing to it.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // Shorter than before: Windows put the old one aside and began a new one.
            file.Position = Math.Max(file.Length < from ? 0 : from, file.Length - MaxBytes);
            var bytes = new byte[(int)Math.Min(file.Length - file.Position, MaxBytes)];
            int read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return WindowsInstallLog.Pick(Encoding.UTF8.GetString(bytes, 0, read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return "";
        }
    }
}
