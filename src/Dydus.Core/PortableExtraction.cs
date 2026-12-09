namespace Dydus.Core;

/// <summary>Where the portable (single-file) app was unpacked, and which folders there are DYDUŚ's.</summary>
/// <param name="Root">The .NET extraction folder, <c>%TEMP%\.net</c> by default.</param>
/// <param name="AppFolder">The folder named after this exe, inside <paramref name="Root"/>.</param>
/// <param name="Current">This run's folder, inside <paramref name="AppFolder"/>.</param>
public sealed record PortableExtraction(string Root, string AppFolder, string Current)
{
    /// <summary>
    /// The folder of a portable DYDUŚ: <c>Dydus</c> or <c>Dydus-&lt;version&gt;-portable</c> (the release file name).
    /// WHY by these names only: the .NET host names the folder after the exe file, so every release's portable exe gets
    /// its own folder; a renamed exe could share a name with another program's folder, which is never touched.
    /// </summary>
    public static bool IsAppFolder(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        const string prefix = ProductInfo.AsciiName + "-";
        const string suffix = "-portable";
        return name.Equals(ProductInfo.AsciiName, StringComparison.OrdinalIgnoreCase)
            || (name.Length > prefix.Length + suffix.Length
                && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Where this app was unpacked, or null when it is not a single-file app (it runs from its own folder) or the
    /// folders don't look like the .NET host's layout.
    /// </summary>
    /// <param name="baseDirectory"><see cref="AppContext.BaseDirectory"/>: for a single-file app with its content
    /// unpacked, the folder it was unpacked into.</param>
    /// <param name="processPath"><see cref="Environment.ProcessPath"/>: the exe the user started.</param>
    /// <remarks>
    /// The .NET host unpacks into <c>&lt;root&gt;\&lt;exe name without .exe&gt;\&lt;bundle id&gt;</c> (seen with .NET 10:
    /// the same exe renamed unpacked into a folder with the new name).
    /// </remarks>
    public static PortableExtraction? Locate(string baseDirectory, string? processPath)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        if (processPath is null)
        {
            return null;
        }

        string current = baseDirectory.TrimEnd('\\', '/');
        int separator = processPath.LastIndexOfAny(['\\', '/']);

        // A drive root's folder ("D:") still counts: the exe may sit there.
        if (separator < 0 || current.Equals(processPath[..separator].TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string exeName = FileName(processPath);
        if (exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            exeName = exeName[..^4];
        }

        return Parent(current) is { } app
            && Parent(app) is { } root
            && FileName(app).Equals(exeName, StringComparison.OrdinalIgnoreCase)
            ? new PortableExtraction(root, app, current)
            : null;
    }

    /// <summary>The folder above <paramref name="path"/>, or null at a drive root or for a bare name.</summary>
    private static string? Parent(string path)
    {
        string trimmed = path.TrimEnd('\\', '/');
        int separator = trimmed.LastIndexOfAny(['\\', '/']);
        // Never a drive root: the extraction folders are always below one.
        if (separator <= 0 || trimmed[..separator].EndsWith(':'))
        {
            return null;
        }

        return trimmed[..separator];
    }

    private static string FileName(string path) => WindowsPath.FileName(path.TrimEnd('\\', '/'));
}
