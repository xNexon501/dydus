using System.Globalization;
using System.Text;

namespace Dydus.Core;

/// <summary>
/// A local text file per crash (an exception nothing handled). Nothing is sent anywhere: the file is there for the
/// user to read or attach to a bug report.
/// </summary>
public static class CrashLog
{
    /// <summary>Only the newest files are kept.</summary>
    public const int Kept = 10;

    private const string Prefix = "crash-";
    private const string Extension = ".txt";

    /// <summary>The file's text: time, version, Windows version and the exception with its inner exceptions and stacks.</summary>
    public static string Format(Exception exception, DateTimeOffset utcNow, string version, string windowsVersion, string process)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"{ProductInfo.AsciiName} crash report\n");
        text.Append(CultureInfo.InvariantCulture, $"Time (UTC): {utcNow.UtcDateTime:yyyy-MM-dd HH:mm:ss.fff}\n");
        text.Append(CultureInfo.InvariantCulture, $"Program: {process}\n");
        text.Append(CultureInfo.InvariantCulture, $"Version: {version}\n");
        text.Append(CultureInfo.InvariantCulture, $"Windows: {windowsVersion}\n\n");

        // Exception.ToString has the type, message and stack of the exception and of every inner exception
        // (all of them for an AggregateException).
        text.Append(exception.ToString().ReplaceLineEndings("\n"));
        text.Append('\n');
        return text.ToString();
    }

    /// <summary>
    /// Writes a crash file into the folder <paramref name="folder"/> returns and deletes all but the newest
    /// <see cref="Kept"/>. Never throws: it runs while the process is going down.
    /// </summary>
    /// <param name="folder">Called inside the guard, so a folder that can't be opened is one more failure it swallows.</param>
    /// <returns>The file written, or null when it could not be.</returns>
    public static string? Write(Func<string> folder, Exception exception, string process)
    {
        try
        {
            ArgumentNullException.ThrowIfNull(folder);
            string directory = folder();
            Directory.CreateDirectory(directory);
            var now = DateTimeOffset.UtcNow;
            string path = Path.Combine(directory, FileName(now));
            string text = Format(exception, now, ProductInfo.Version, Environment.OSVersion.Version.ToString(), process);

            // CreateNew: two crashes in the same millisecond keep the first file rather than mixing both.
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(text);
            }

            Prune(directory, Kept);
            return path;
        }
#pragma warning disable CA1031 // Last-chance handler: any failure here must not hide the crash being reported.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    /// <summary><c>crash-20261207-125339-434.txt</c>: UTC time, so names sort by age.</summary>
    public static string FileName(DateTimeOffset utcNow) =>
        Prefix + utcNow.UtcDateTime.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + Extension;

    /// <summary>Deletes all but the newest <paramref name="keep"/> crash files (by name) in <paramref name="directory"/>.</summary>
    public static void Prune(string directory, int keep)
    {
        var old = Directory.EnumerateFiles(directory, Prefix + "*" + Extension)
            .Order(StringComparer.Ordinal)
            .SkipLast(keep);
        foreach (string file in old)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Kept for the next prune; one file too many is no harm.
            }
        }
    }
}
