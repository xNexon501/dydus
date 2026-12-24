using System.Globalization;
using System.Xml.Linq;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Sources.Oem;

/// <summary>A Dell platform catalog as the index names it.</summary>
/// <param name="Model">Dell's model name, e.g. "XPS 13 9340".</param>
public sealed record DellPlatformCatalog(string Model, PackageDownload Download);

/// <summary>
/// Dell's driver catalogs for client PCs, the ones Dell Command Update 3.x and SupportAssist read (Dell KB 000453493):
/// a signed index CAB naming one signed catalog CAB per platform (by System SKU), each listing that model's packages
/// with SHA-256 and, per device, its hardware IDs and the INF's driver version. Dell doesn't publish the schema; it
/// is read from the files Dell served on 2026-12-01 (trimmed copies in tests/fixtures/dell). Anything unexpected is
/// a <see cref="SourceException"/> or a skipped package, never a guess.
/// </summary>
public static class DellCatalog
{
    public const string SourceName = "Dell";

    /// <summary>
    /// WHY downloads.dell.com and not dl.dell.com, which the KB names: dl.dell.com refuses non-browser clients (403),
    /// and the index itself names downloads.dell.com (<c>baseLocation</c>, HTTPS) for every file it lists.
    /// </summary>
    public const string Host = "downloads.dell.com";

    /// <summary>Dell's pages for people, only opened in the user's browser. WHY not fetched: it refuses programs (403).</summary>
    public const string PageHost = "www.dell.com";

    public static readonly Uri IndexUri = new($"https://{Host}/catalog/CatalogIndexPC.cab");

    public static readonly IReadOnlySet<string> Hosts = new HashSet<string>([Host], StringComparer.OrdinalIgnoreCase);

    /// <summary>The index was 4.5 MB of UTF-16 (2.3 M characters) on 2026-12-01.</summary>
    public const long MaxIndexCharacters = 32L << 20;

    /// <summary>The XPS 13 9340 catalog was 4.2 MB of UTF-16 (181 packages) on 2026-11-29.</summary>
    public const long MaxPlatformCharacters = 64L << 20;

    private static readonly XNamespace _ns = "openmanage/cm/dm";

    /// <summary>
    /// Dell's operating system codes per Windows version and architecture, as seen in the catalogs (2026-11-29).
    /// WHY only these: the others are Windows editions DYDUŚ doesn't target (IoT/LTSC, SE, Teams Rooms, WinPE)
    /// or old Windows; a package listed only for those is not offered.
    /// </summary>
    private static readonly Dictionary<string, (bool Windows11, string Architecture)> _osCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["W21H4"] = (true, "amd64"),
        ["W21P4"] = (true, "amd64"),
        ["W11AH"] = (true, "arm64"),
        ["W11AP"] = (true, "arm64"),
        ["W10H4"] = (false, "amd64"),
        ["W10P4"] = (false, "amd64"),
        ["W10H2"] = (false, "x86"),
        ["W10P2"] = (false, "x86"),
    };

    /// <summary>The platform catalog for <paramref name="systemId"/>, or null when Dell lists no catalog for it.</summary>
    /// <param name="indexXml">The XML from the index CAB (its signature already checked).</param>
    /// <exception cref="SourceException">Not the expected format.</exception>
    public static DellPlatformCatalog? FindPlatform(Stream indexXml, string systemId)
    {
        ArgumentException.ThrowIfNullOrEmpty(systemId);
        var root = SafeXml.Load(indexXml, MaxIndexCharacters, "The Dell catalog index").Root;
        if (root?.Name != _ns + "ManifestIndex")
        {
            throw new SourceException("The Dell catalog index has an unexpected format.");
        }

        CheckBase(root, "The Dell catalog index");
        foreach (var group in root.Elements(_ns + "GroupManifest"))
        {
            var model = group.Element(_ns + "SupportedSystems")?.Elements(_ns + "Brand").Elements(_ns + "Model")
                .FirstOrDefault(m => string.Equals((string?)m.Attribute("systemID"), systemId, StringComparison.OrdinalIgnoreCase));
            if (model is null)
            {
                continue;
            }

            var info = group.Element(_ns + "ManifestInformation")
                ?? throw new SourceException($"The Dell catalog index names no catalog file for system {systemId}.");
            string name = Display(model) ?? systemId;
            var download = Download(info, ".cab")
                ?? throw new SourceException($"The Dell catalog index has an unexpected catalog entry for system {systemId}.");
            return new DellPlatformCatalog(name, download);
        }

        return null;
    }

    /// <summary>
    /// One candidate per device of every driver package Dell lists for <paramref name="systemId"/> on the platform's
    /// Windows version (10 or 11) and architecture. Left out: BIOS, firmware and applications (only <c>DRVR</c> packages), graphics
    /// drivers (Video category: graphics cards have their own update path), and devices without a hardware ID or a
    /// driver version (INF extensions, packages that only describe an application).
    /// </summary>
    /// <param name="platformXml">The XML from the platform catalog CAB (signature and SHA-256 already checked).</param>
    /// <exception cref="SourceException">Not the expected format.</exception>
    public static IReadOnlyList<DriverCandidate> Candidates(Stream platformXml, string systemId, TargetPlatform platform)
    {
        ArgumentException.ThrowIfNullOrEmpty(systemId);
        ArgumentNullException.ThrowIfNull(platform);
        var root = SafeXml.Load(platformXml, MaxPlatformCharacters, "The Dell platform catalog").Root;
        if (root?.Name != _ns + "Manifest")
        {
            throw new SourceException("The Dell platform catalog has an unexpected format.");
        }

        CheckBase(root, "The Dell platform catalog");
        bool windows11 = platform.Build >= WindowsVersion.FirstWindows11Build;
        var result = new List<DriverCandidate>();
        foreach (var component in root.Elements(_ns + "SoftwareComponent"))
        {
            if ((string?)component.Element(_ns + "ComponentType")?.Attribute("value") != "DRVR"
                || (string?)component.Element(_ns + "Category")?.Attribute("value") == "VI"
                || !ForSystem(component, systemId))
            {
                continue;
            }

            var architectures = component.Element(_ns + "SupportedOperatingSystems")?.Elements(_ns + "OperatingSystem")
                .Select(os => _osCodes.GetValueOrDefault((string?)os.Attribute("osCode") ?? ""))
                .Where(os => os.Architecture is not null && os.Windows11 == windows11)
                .Select(os => os.Architecture)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray() ?? [];
            if (!architectures.Contains(platform.Architecture, StringComparer.OrdinalIgnoreCase)
                || Download(component, ".exe") is not { } download
                || ReleaseDate((string?)component.Attribute("releaseDate")) is not { } date)
            {
                continue;
            }

            string id = (string?)component.Attribute("releaseID") ?? "";
            string title = Display(component.Element(_ns + "Name")) ?? id;
            string? category = Display(component.Element(_ns + "Category"));
            long? size = long.TryParse((string?)component.Attribute("size"), NumberStyles.None, CultureInfo.InvariantCulture, out long s) ? s : null;
            var notes = Page((string?)component.Element(_ns + "ImportantInfo")?.Attribute("URL"));
            foreach (var device in component.Element(_ns + "SupportedDCHDevices")?.Elements(_ns + "Device") ?? [])
            {
                var ids = HardwareIds(device);
                if (ids.Count == 0 || !DriverVersion.TryParse((string?)device.Attribute("version"), out var version))
                {
                    continue;
                }

                result.Add(new DriverCandidate
                {
                    Source = SourceName,
                    Id = id,
                    Title = title,
                    Version = version,

                    // WHY the package's release date: Dell gives no date per driver. It is never earlier than the
                    // INF's own date, and the INF is ranked again against the installed driver before installing.
                    Date = date,
                    Class = category,
                    Architectures = architectures,
                    MinOsBuild = windows11 ? WindowsVersion.FirstWindows11Build : 10240,
                    HardwareIds = ids,
                    SizeBytes = size,
                    Download = download,
                    ReleaseNotes = notes,
                });
            }
        }

        return result;
    }

    /// <summary>
    /// Hardware IDs as Windows spells them: <c>PCIInfo</c> becomes <c>PCI\VEN_v&amp;DEV_d[&amp;SUBSYS_ssssvvvv]</c>,
    /// <c>Generic</c> entries (USB, ACPI, HID, SWC ...) are taken as they are.
    /// </summary>
    private static List<string> HardwareIds(XElement device)
    {
        var ids = new List<string>();
        foreach (var pci in device.Elements(_ns + "PCIInfo"))
        {
            string? vendor = Hex4((string?)pci.Attribute("vendorID"));
            string? dev = Hex4((string?)pci.Attribute("deviceID"));
            if (vendor is null || dev is null)
            {
                continue;
            }

            string? subDevice = Hex4((string?)pci.Attribute("subDeviceID"));
            string? subVendor = Hex4((string?)pci.Attribute("subVendorID"));
            ids.Add(subDevice is not null && subVendor is not null
                ? $"PCI\\VEN_{vendor}&DEV_{dev}&SUBSYS_{subDevice}{subVendor}"
                : $"PCI\\VEN_{vendor}&DEV_{dev}");
        }

        foreach (var generic in device.Elements(_ns + "Generic"))
        {
            string id = generic.Value.Trim();
            if (id.Length is > 0 and <= 200 && id.Contains('\\', StringComparison.Ordinal) && !id.Any(char.IsWhiteSpace))
            {
                ids.Add(id.ToUpperInvariant());
            }
        }

        return ids;
    }

    private static bool ForSystem(XElement component, string systemId) =>
        component.Element(_ns + "SupportedSystems")?.Elements(_ns + "Brand").Elements(_ns + "Model")
            .Any(m => string.Equals((string?)m.Attribute("systemID"), systemId, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// The file an entry points to, on <see cref="Host"/>, with its SHA-256. Null when the path isn't a plain relative
    /// path to a file with <paramref name="extension"/>, or the SHA-256 is missing.
    /// </summary>
    private static PackageDownload? Download(XElement entry, string extension)
    {
        string path = (string?)entry.Attribute("path") ?? "";
        string[] parts = path.Split('/');
        if (path.Length is 0 or > 300
            || parts.Any(p => p.Length == 0 || p is "." or ".." || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            || !path.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? hex = entry.Element(_ns + "Cryptography")?.Elements(_ns + "Hash")
            .FirstOrDefault(h => string.Equals((string?)h.Attribute("algorithm"), "SHA256", StringComparison.OrdinalIgnoreCase))?.Value.Trim();
        if (hex is not { Length: 64 } || !hex.All(char.IsAsciiHexDigit))
        {
            return null;
        }

        return new PackageDownload(new Uri($"https://{Host}/{path}"), parts[^1], Convert.FromHexString(hex), null);
    }

    /// <summary>A page of Dell's support site; null for any other address.</summary>
    private static Uri? Page(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var page) && page.Scheme == Uri.UriSchemeHttps && page.IsDefaultPort && page.UserInfo.Length == 0
            && string.Equals(page.Host, PageHost, StringComparison.OrdinalIgnoreCase) && page.AbsolutePath.StartsWith("/support/", StringComparison.OrdinalIgnoreCase)
                ? page
                : null;

    /// <summary>WHY: every path is taken relative to this base; a catalog naming another host or plain HTTP is refused.</summary>
    private static void CheckBase(XElement root, string what)
    {
        if (!string.Equals((string?)root.Attribute("baseLocation"), Host, StringComparison.OrdinalIgnoreCase))
        {
            throw new SourceException($"{what} names an unexpected download host.");
        }

        if (root.Attribute("baseLocationAccessProtocols") is { } protocols && !protocols.Value.Split(',').Contains("HTTPS", StringComparer.OrdinalIgnoreCase))
        {
            throw new SourceException($"{what} doesn't offer HTTPS.");
        }
    }

    /// <summary>Dell writes "February 19, 2024", sometimes without the space after the comma ("November 09,2026").</summary>
    private static DateOnly? ReleaseDate(string? value) =>
        DateOnly.TryParseExact(value?.Replace(", ", ",", StringComparison.Ordinal), "MMMM d,yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;

    private static string? Display(XElement? element) =>
        element?.Elements(_ns + "Display").FirstOrDefault(d => (string?)d.Attribute("lang") is null or "en")?.Value.Trim() is { Length: > 0 } text ? text : null;

    private static string? Hex4(string? value) =>
        value is { Length: 4 } v && v.All(char.IsAsciiHexDigit) ? v.ToUpperInvariant() : null;
}
