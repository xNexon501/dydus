namespace Dydus.Core;

/// <summary>
/// The folders that .NET unpacked a portable DYDUŚ up to 0.6.1 into, <c>%TEMP%\.net\&lt;exe name&gt;\&lt;bundle id&gt;</c>. Newer ones
/// don't use them, so they only have to be found and deleted.
/// </summary>
public static class PortableExtraction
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
}
