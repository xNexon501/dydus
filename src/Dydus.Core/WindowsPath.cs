namespace Dydus.Core;

/// <summary>
/// The parts of <see cref="Path"/> that DYDUŚ needs for paths it reads, with Windows rules on every OS. WHY not
/// <see cref="Path"/>: those paths (INF paths from the device properties, file paths inside a driver package) are
/// always Windows paths, but <see cref="Path"/> follows the OS it runs on. On Linux it knows no '\' separator, so
/// <c>Path.GetFileName(@"C:\Windows\INF\oem1.inf")</c> is the whole string there. Core stays platform-neutral
/// (see its project file), and these give the same results as <see cref="Path"/> on Windows for the paths handled.
/// Public so the engine reads such paths the same way and its tests run on Linux too.
/// </summary>
public static class WindowsPath
{
    /// <summary>The part after the last '\', '/' or drive colon, like <see cref="Path.GetFileName(string)"/> on Windows.</summary>
    public static string FileName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path[(path.AsSpan().LastIndexOfAny('\\', '/', ':') + 1)..];
    }

    /// <summary>
    /// The folders before the last '\' or '/', joined with '\', or "" when there are none. Like
    /// <see cref="Path.GetDirectoryName(string)"/> on Windows for relative paths, which are the only ones it is meant
    /// for (package-relative INF paths); a rooted path loses its root here.
    /// </summary>
    public static string DirectoryName(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string[] parts = path.Split('\\', '/');
        return string.Join('\\', parts[..^1].Where(p => p.Length > 0));
    }

    /// <summary>
    /// <paramref name="first"/> and <paramref name="second"/> joined with '\', like <see cref="Path.Combine(string, string)"/>
    /// on Windows: a rooted <paramref name="second"/> ('\' or '/' first, or a drive letter) replaces <paramref name="first"/>.
    /// </summary>
    public static string Combine(string first, string second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.Length == 0 || IsRooted(second))
        {
            return second;
        }

        if (second.Length == 0)
        {
            return first;
        }

        return first[^1] is '\\' or '/' ? first + second : first + '\\' + second;
    }

    /// <summary>
    /// Whether the path does not depend on the current drive or folder, like <see cref="Path.IsPathFullyQualified(string)"/>
    /// on Windows: a drive letter, colon and separator (<c>C:\</c>), or two separators first (UNC <c>\\server\share</c>
    /// and device paths like <c>\\?\C:\</c>). Not <c>C:folder</c> or <c>\folder</c>.
    /// </summary>
    public static bool IsFullyQualified(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/')
            || (path.Length >= 2 && path[0] is '\\' or '/' && path[1] is '\\' or '/');
    }

    private static bool IsRooted(string path) =>
        path.Length > 0 && (path[0] is '\\' or '/' || (path.Length > 1 && path[1] == ':' && char.IsAsciiLetter(path[0])));
}
