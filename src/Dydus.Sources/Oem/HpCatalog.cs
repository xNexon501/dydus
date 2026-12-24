using System.Globalization;
using System.Xml.Linq;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Sources.Oem;

/// <summary>An HP reference file to fetch.</summary>
/// <param name="Build">The build of the Windows release the file is for (the oldest build its SoftPaqs are offered on).</param>
/// <param name="Release">HP's name of that release, e.g. "25H2" or "2009" (as in the SoftPaqs' OS lists).</param>
public sealed record HpReference(Uri Uri, int Build, string Release);

/// <summary>
/// HP's reference files, the ones HP Image Assistant and HP's own PowerShell module (HP CMSL, <c>HP.Softpaq</c>) read: a
/// signed platform list naming, per board (baseboard product, 4 hex digits), the Windows releases HP has a reference
/// file for, and one signed reference file per board and release listing the SoftPaqs with SHA-256 and, per hardware
/// ID, the SoftPaq and driver version for it. HP doesn't publish the schema; it is read from the files HP served on
/// 2026-12-01 (trimmed copies in tests/fixtures/hp) and from how HP CMSL 1.9.1 builds the URLs. Anything unexpected
/// is a <see cref="SourceException"/> or a skipped entry, never a guess.
/// </summary>
public static class HpCatalog
{
    public const string SourceName = "HP";

    public const string ReferenceHost = "hpia.hpcloud.hp.com";

    /// <summary>WHY: the reference files name SoftPaqs on ftp.hp.com without a scheme; HP CMSL fetches them over HTTPS.</summary>
    public const string SoftPaqHost = "ftp.hp.com";

    public static readonly Uri PlatformListUri = new($"https://{ReferenceHost}/ref/platformList.cab");

    public static readonly IReadOnlySet<string> Hosts = new HashSet<string>([ReferenceHost, SoftPaqHost], StringComparer.OrdinalIgnoreCase);

    /// <summary>The platform list was 2.6 MB of UTF-8 on 2026-12-01.</summary>
    public const long MaxPlatformListCharacters = 32L << 20;

    /// <summary>The EliteBook 840 G8 reference (Windows 11 25H2) was 1.5 MB on 2026-12-01.</summary>
    public const long MaxReferenceCharacters = 64L << 20;

    /// <summary>
    /// The reference file for <paramref name="boardId"/> and the platform's Windows version, or null when HP lists none
    /// that fits. HP has one file per Windows release; the newest release not newer than the running build is taken
    /// (WHY not a newer one: its SoftPaqs may need that release). Only 64-bit x64 references exist for most boards;
    /// other architectures get null.
    /// </summary>
    /// <param name="platformListXml">The XML from <c>platformList.cab</c> (its signature already checked).</param>
    /// <exception cref="SourceException">Not the expected format.</exception>
    public static HpReference? Reference(Stream platformListXml, string boardId, TargetPlatform platform)
    {
        ArgumentException.ThrowIfNullOrEmpty(boardId);
        ArgumentNullException.ThrowIfNull(platform);
        var root = SafeXml.Load(platformListXml, MaxPlatformListCharacters, "The HP platform list").Root;
        if (root?.Name != "ImagePal")
        {
            throw new SourceException("The HP platform list has an unexpected format.");
        }

        if (!string.Equals(platform.Architecture, "amd64", StringComparison.OrdinalIgnoreCase) || !IsHex4(boardId))
        {
            return null;
        }

        bool windows11 = platform.Build >= WindowsVersion.FirstWindows11Build;
        var best = root.Elements("Platform")
            .Where(p => string.Equals(((string?)p.Element("SystemID"))?.Trim(), boardId, StringComparison.OrdinalIgnoreCase))
            .Elements("OS")
            .Select(os => (
                Release: ((string?)os.Element("OSReleaseIdFilename"))?.Trim() ?? "",
                Build: int.TryParse((string?)os.Element("OSBuildId"), NumberStyles.None, CultureInfo.InvariantCulture, out int b) ? b : 0,
                Windows11: string.Equals((string?)os.Element("IsWindows11"), "true", StringComparison.OrdinalIgnoreCase),
                Bits: ((string?)os.Element("OSArchitecture"))?.Trim()))
            .Where(os => os.Bits == "64" && os.Windows11 == windows11 && os.Build > 0 && os.Build <= platform.Build
                && os.Release.Length is > 0 and <= 8 && os.Release.All(char.IsAsciiLetterOrDigit))
            .OrderByDescending(os => os.Build)
            .FirstOrDefault();
        if (best.Build == 0)
        {
            return null;
        }

        string id = boardId.ToLowerInvariant();
        string version = windows11 ? "11.0" : "10.0";
        return new HpReference(new Uri($"https://{ReferenceHost}/ref/{id}/{id}_64_{version}.{best.Release.ToLowerInvariant()}.cab"), best.Build, best.Release.ToUpperInvariant());
    }

    /// <summary>
    /// One candidate per hardware ID HP lists for a driver SoftPaq (category "Driver - ..."), on the platform's Windows
    /// version. Left out: BIOS, firmware, docks, software and diagnostics, graphics drivers (graphics cards have their
    /// own update path), and SoftPaqs without a usable URL or SHA-256.
    /// </summary>
    /// <param name="referenceXml">The XML from the reference CAB (its signature already checked).</param>
    /// <param name="reference">The reference file the XML came from (<see cref="Reference"/>).</param>
    /// <exception cref="SourceException">Not the expected format.</exception>
    public static IReadOnlyList<DriverCandidate> Candidates(Stream referenceXml, TargetPlatform platform, HpReference reference)
    {
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(reference);
        var root = SafeXml.Load(referenceXml, MaxReferenceCharacters, "The HP reference file").Root;
        if (root?.Name != "ImagePal" || root.Element("Solutions") is not { } solutions || root.Element("Devices") is not { } devices)
        {
            throw new SourceException("The HP reference file has an unexpected format.");
        }

        bool windows11 = platform.Build >= WindowsVersion.FirstWindows11Build;
        var softPaqs = new Dictionary<string, SoftPaq>(StringComparer.OrdinalIgnoreCase);
        foreach (var update in solutions.Elements("UpdateInfo"))
        {
            if (SoftPaqOf(update, windows11, reference.Release) is { } softPaq)
            {
                softPaqs.TryAdd(softPaq.Id, softPaq);
            }
        }

        var result = new List<DriverCandidate>();
        foreach (var device in devices.Elements("Device"))
        {
            string id = ((string?)device.Element("DeviceId"))?.Trim().ToUpperInvariant() ?? "";
            if (id.Length is 0 or > 200 || !id.Contains('\\', StringComparison.Ordinal) || id.Any(char.IsWhiteSpace)
                || !DriverVersion.TryParse((string?)device.Element("DriverVersion"), out var version)
                || !DateOnly.TryParseExact((string?)device.Element("DriverDate"), "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                continue;
            }

            foreach (string idRef in device.Element("Solutions")?.Elements("UpdateInfo").Select(u => (string?)u.Attribute("IdRef") ?? "").Distinct(StringComparer.OrdinalIgnoreCase) ?? [])
            {
                if (!softPaqs.TryGetValue(idRef, out var softPaq))
                {
                    continue;
                }

                result.Add(new DriverCandidate
                {
                    Source = SourceName,
                    Id = softPaq.Id,
                    Title = softPaq.Name,
                    Version = version,
                    Date = date,
                    Class = softPaq.Category,
                    Architectures = ["amd64"],
                    MinOsBuild = reference.Build,
                    HardwareIds = [id],
                    SizeBytes = softPaq.Size,
                    Download = softPaq.Download,
                    ReleaseNotes = softPaq.ReleaseNotes,
                });
            }
        }

        return result;
    }

    private sealed record SoftPaq(string Id, string Name, string Category, long? Size, PackageDownload Download, Uri? ReleaseNotes);

    private static SoftPaq? SoftPaqOf(XElement update, bool windows11, string release)
    {
        string id = ((string?)update.Element("Id"))?.Trim() ?? "";
        string category = ((string?)update.Element("Category"))?.Trim() ?? "";
        if (!category.StartsWith("Driver - ", StringComparison.OrdinalIgnoreCase)
            || category.Equals("Driver - Graphics", StringComparison.OrdinalIgnoreCase)
            || id.Length is < 3 or > 16 || !id.StartsWith("sp", StringComparison.OrdinalIgnoreCase) || !id[2..].All(char.IsAsciiDigit))
        {
            return null;
        }

        // WHY the OS list: a SoftPaq in a Windows 11 25H2 reference may still be listed for older releases or for
        // Windows 10 only. HP names a whole Windows version ("W11", "WT64": 64-bit Windows 10) or one release of it
        // ("W11_25H2", "WT64_22H2"); either must fit the reference's release. IoT-only entries ("W11IOT_24H2",
        // "WTIOT64") are left out: DYDUŚ doesn't tell IoT editions apart.
        string[] os = (((string?)update.Element("SupportedOS")) ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        string family = windows11 ? "W11" : "WT64";
        if (!os.Any(o => o.Equals(family, StringComparison.OrdinalIgnoreCase) || o.Equals($"{family}_{release}", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (Download((string?)update.Element("Url"), (string?)update.Element("SHA256")) is not { } download)
        {
            return null;
        }

        string name = ((string?)update.Element("Name"))?.Trim() is { Length: > 0 } n ? n : id;
        long? size = long.TryParse((string?)update.Element("Size"), NumberStyles.None, CultureInfo.InvariantCulture, out long s) ? s : null;
        return new SoftPaq(id.ToLowerInvariant(), name, category, size, download, Address((string?)update.Element("ReleaseNotesUrl"), ".html"));
    }

    /// <summary>Null without a usable address (<see cref="Address"/>) or SHA-256.</summary>
    private static PackageDownload? Download(string? url, string? sha256)
    {
        string hex = sha256?.Trim() ?? "";
        return Address(url, ".exe") is { } address && hex.Length == 64 && hex.All(char.IsAsciiHexDigit)
            ? new PackageDownload(address, address.Segments[^1], Convert.FromHexString(hex), null)
            : null;
    }

    /// <summary>
    /// <c>ftp.hp.com/pub/softpaq/sp144001-144500/sp144427.exe</c> (no scheme) becomes an HTTPS URL on <see cref="SoftPaqHost"/>.
    /// Null for another host, a scheme other than HTTPS, a path that isn't plain, or another <paramref name="extension"/>.
    /// </summary>
    private static Uri? Address(string? url, string extension)
    {
        string value = url?.Trim() ?? "";
        if (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            value = value["https://".Length..];
        }

        string[] parts = value.Split('/');
        if (parts.Length < 2 || !string.Equals(parts[0], SoftPaqHost, StringComparison.OrdinalIgnoreCase)
            || parts.Skip(1).Any(p => p.Length == 0 || p is "." or ".." || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            || !parts[^1].EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new Uri($"https://{SoftPaqHost}/{string.Join('/', parts.Skip(1))}");
    }

    private static bool IsHex4(string value) => value.Length == 4 && value.All(char.IsAsciiHexDigit);
}
