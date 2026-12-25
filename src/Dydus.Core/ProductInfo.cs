using System.Reflection;

namespace Dydus.Core;

/// <summary>Product name and version shown by the CLI and, later, the GUI.</summary>
public static class ProductInfo
{
    public const string Name = "DYDUŚ";

    /// <summary>"Definitely Yours Driver Updater Software", what the letters of <see cref="Name"/> stand for.</summary>
    public const string LongName = "Definitely Yours Driver Updater Software";

    /// <summary>
    /// <see cref="Name"/> without the Polish letter, for places that take ASCII only: the HTTP User-Agent header
    /// (header values are ASCII, a non-ASCII product token is rejected) and file or folder names.
    /// </summary>
    public const string AsciiName = "Dydus";

    public const string Tagline = "Open-source driver updater for Windows. No ads, no tracking.";

    public const string RepositoryUrl = "https://github.com/xNexon501/dydus";

    /// <summary>
    /// Version from <c>AssemblyInformationalVersion</c>, without the "+commit" suffix the SDK appends
    /// when building from a git repository.
    /// </summary>
    public static string Version { get; } = ReadVersion();

    /// <summary>The libraries DYDUŚ uses and their licenses (THIRD-PARTY-NOTICES.txt of the repository).</summary>
    public static string ReadNotices()
    {
        using var reader = new StreamReader(typeof(ProductInfo).Assembly.GetManifestResourceStream("third-party-notices.txt")!);
        return reader.ReadToEnd();
    }

    private static string ReadVersion()
    {
        var informational = typeof(ProductInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (string.IsNullOrEmpty(informational))
        {
            return "0.0.0";
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        return plus >= 0 ? informational[..plus] : informational;
    }
}
