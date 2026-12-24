using System.Globalization;
using System.Security.Cryptography;
using System.Xml.Linq;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Sources.Oem;

/// <summary>One package a Lenovo model catalog lists: where its descriptor is and the descriptor's SHA-256.</summary>
public sealed record LenovoPackageRef(Uri Descriptor, byte[] Sha256, string Category);

/// <summary>
/// Lenovo's model catalogs, the ones Lenovo System Update, Thin Installer and Update Retriever read
/// (<c>https://download.lenovo.com/catalog/&lt;machine type&gt;_Win11.xml</c>): an unsigned list of package descriptors
/// with their SHA-256, and per package a descriptor naming the package type, the devices and driver version it is for
/// (<c>DetectInstall/_Driver</c>), when it applies (<c>Dependencies</c>), and the package EXE with its SHA-256.
/// <para>
/// Lenovo's "Deployment Guide: Lenovo System Update Suite" names the package types (1 application, 2 driver, 3 BIOS,
/// 4 firmware) and the hosts (<c>download.lenovo.com/catalog</c> and <c>/pccbbs</c>); the rest is read from the files
/// Lenovo served on 2026-12-04 for the ThinkPad 20XW (trimmed copies in tests/fixtures/lenovo). The descriptors carry an
/// XML signature made with a certificate that expired in 2021; it is not used. Trust comes from HTTPS to Lenovo's host,
/// the catalog's SHA-256 of each descriptor, the descriptor's SHA-256 of the package, and the package's Lenovo
/// Authenticode signature. Anything unexpected is a <see cref="SourceException"/> or a skipped entry, never a guess.
/// </para>
/// </summary>
public static class LenovoCatalog
{
    public const string SourceName = "Lenovo";

    public const string Host = "download.lenovo.com";

    public static readonly IReadOnlySet<string> Hosts = new HashSet<string>([Host], StringComparer.OrdinalIgnoreCase);

    /// <summary>The 20XW catalog was 14 KB on 2026-12-04.</summary>
    public const int MaxCatalogBytes = 4 << 20;

    /// <summary>Descriptors were 3-30 KB; the camera one, listing 200 USB IDs, the largest.</summary>
    public const int MaxDescriptorBytes = 2 << 20;

    /// <summary>WHY a limit: every package costs a request at each check.</summary>
    public const int MaxPackages = 400;

    private const int DriverPackageType = 2;

    /// <summary>
    /// The catalog for <paramref name="machineType"/> on the platform's Windows version, or null when there is none to
    /// fetch: Lenovo's packages are x64, so other architectures get none.
    /// </summary>
    public static Uri? CatalogUri(string machineType, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        if (!string.Equals(platform.Architecture, "amd64", StringComparison.OrdinalIgnoreCase)
            || machineType is not { Length: 4 } || !machineType.All(char.IsAsciiLetterOrDigit))
        {
            return null;
        }

        string windows = platform.Build >= WindowsVersion.FirstWindows11Build ? "Win11" : "Win10";
        return new Uri($"https://{Host}/catalog/{machineType.ToUpperInvariant()}_{windows}.xml");
    }

    /// <summary>
    /// The packages the catalog lists, without graphics drivers (graphics cards have their own update path) and without
    /// entries whose descriptor isn't on Lenovo's host over HTTPS or has no SHA-256. The package type is only in the
    /// descriptor, so BIOS, firmware and applications are still in this list.
    /// </summary>
    /// <exception cref="SourceException">Not the expected format.</exception>
    public static IReadOnlyList<LenovoPackageRef> Packages(Stream catalogXml)
    {
        var root = SafeXml.Load(catalogXml, MaxCatalogBytes, "The Lenovo catalog").Root;
        if (root?.Name != "packages")
        {
            throw new SourceException("The Lenovo catalog has an unexpected format.");
        }

        var result = new List<LenovoPackageRef>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in root.Elements("package"))
        {
            string category = ((string?)package.Element("category"))?.Trim() ?? "";
            var checksum = package.Element("checksum");
            string hex = ((string?)checksum)?.Trim() ?? "";
            if (category.Equals("Display and Video Graphics", StringComparison.OrdinalIgnoreCase)
                || !string.Equals((string?)checksum?.Attribute("type"), "sha256", StringComparison.OrdinalIgnoreCase)
                || !IsSha256(hex)
                || LenovoUri((string?)package.Element("location"), ".xml") is not { } location
                || !seen.Add(location.AbsoluteUri))
            {
                continue;
            }

            if (result.Count == MaxPackages)
            {
                throw new SourceException($"The Lenovo catalog lists more than {MaxPackages} packages.");
            }

            result.Add(new LenovoPackageRef(location, Convert.FromHexString(hex), category));
        }

        return result;
    }

    /// <summary>Whether the bytes are the descriptor the catalog lists, by its SHA-256.</summary>
    public static bool IsDescriptorOf(LenovoPackageRef package, byte[] descriptor)
    {
        ArgumentNullException.ThrowIfNull(package);
        return SHA256.HashData(descriptor).AsSpan().SequenceEqual(package.Sha256);
    }

    /// <summary>
    /// The driver candidates of one package: one per <c>DetectInstall/_Driver</c> whose own conditions aren't false, for
    /// a driver package (type 2) whose <c>Dependencies</c> aren't false on this PC. Empty for any other package.
    /// </summary>
    /// <param name="descriptor">The descriptor's bytes as downloaded.</param>
    /// <param name="package">The catalog entry the descriptor came from.</param>
    /// <param name="biosVersion">The SMBIOS BIOS version, for <c>_Bios</c> conditions; null when unknown.</param>
    /// <param name="deviceIds">The hardware IDs of the scanned devices.</param>
    /// <exception cref="SourceException">The descriptor doesn't match the catalog's SHA-256 or isn't the expected format.</exception>
    public static IReadOnlyList<DriverCandidate> Candidates(
        byte[] descriptor,
        LenovoPackageRef package,
        TargetPlatform platform,
        string? biosVersion,
        IReadOnlyCollection<string> deviceIds)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(deviceIds);
        if (!IsDescriptorOf(package, descriptor))
        {
            throw new SourceException($"The Lenovo descriptor {package.Descriptor} doesn't match the catalog's SHA-256.");
        }

        using var stream = new MemoryStream(descriptor, writable: false);
        var root = SafeXml.Load(stream, MaxDescriptorBytes, $"The Lenovo descriptor {package.Descriptor}").Root;
        if (root?.Name != "Package")
        {
            throw new SourceException($"The Lenovo descriptor {package.Descriptor} has an unexpected format.");
        }

        string id = ((string?)root.Attribute("id"))?.Trim().ToLowerInvariant() ?? "";
        if (!int.TryParse((string?)root.Element("PackageType")?.Attribute("type"), NumberStyles.None, CultureInfo.InvariantCulture, out int type)
            || type != DriverPackageType || id.Length is 0 or > 32 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            return [];
        }

        var conditions = new LenovoConditions(platform, biosVersion, deviceIds);
        if (root.Element("Dependencies") is { } dependencies && conditions.EvaluateAll(dependencies) == false)
        {
            return [];
        }

        if (Download(root, package.Descriptor) is not { } download || root.Element("DetectInstall") is not { } detect)
        {
            return [];
        }

        string title = Title(root) ?? id;
        DateOnly? released = Date((string?)root.Element("ReleaseDate"));
        long? size = long.TryParse((string?)root.Element("Files")?.Element("Installer")?.Element("File")?.Element("Size"), NumberStyles.None, CultureInfo.InvariantCulture, out long s) ? s : null;
        var notes = Readme(root, package.Descriptor);
        var result = new List<DriverCandidate>();
        foreach (var driver in detect.Descendants("_Driver"))
        {
            if (!Applies(driver, detect, conditions)
                || !DriverVersion.TryParse(LenovoVersion.LowerBound((string?)driver.Element("Version")), out var version)
                || (Date((string?)driver.Element("Date")) ?? released) is not { } date)
            {
                continue;
            }

            var ids = HardwareIds(driver, deviceIds);
            if (ids.Count == 0)
            {
                continue;
            }

            result.Add(new DriverCandidate
            {
                Source = SourceName,
                Id = id,
                Title = title,
                Version = version,
                Date = date,
                Class = package.Category,
                Architectures = ["amd64"],

                // WHY the first build of the catalog's Windows version: the catalog is per Windows 10 / 11, and a
                // package's own minimum build is in its Dependencies, already checked above.
                MinOsBuild = platform.Build >= WindowsVersion.FirstWindows11Build ? WindowsVersion.FirstWindows11Build : 10240,
                HardwareIds = ids,
                SizeBytes = size,
                Download = download,
                ReleaseNotes = notes,
            });
        }

        return result;
    }

    /// <summary>
    /// Whether a <c>_Driver</c> applies here: no <c>Not</c> above it, and no condition beside it in an <c>And</c> above
    /// it is false. WHY: Lenovo lists one package for several ThinkPads and picks the device per BIOS family, e.g.
    /// Smart Standby: <c>And(_Bios N23ET*, _Driver SWC\LenovoSmartStandby)</c> or <c>And(Not(_Bios N23ET*), _Driver ACPI\LEN0111)</c>.
    /// </summary>
    private static bool Applies(XElement driver, XElement detect, LenovoConditions conditions)
    {
        for (XElement child = driver, parent = driver.Parent!; child != detect; child = parent, parent = parent.Parent!)
        {
            if (parent.Name.LocalName == "Not")
            {
                return false;
            }

            if (parent.Name.LocalName is "And" or "DetectInstall"
                && parent.Elements().Any(sibling => sibling != child && !sibling.DescendantsAndSelf("_Driver").Any() && conditions.Evaluate(sibling) == false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The IDs a <c>_Driver</c> names. A full ID (with a bus, <c>PCI\...</c>) is kept as it is; a partial one
    /// (<c>VEN_10EC&amp;DEV_0287</c>) becomes the full hardware IDs of the scanned devices that contain it as whole
    /// segments, since the ranker matches whole IDs.
    /// </summary>
    private static List<string> HardwareIds(XElement driver, IReadOnlyCollection<string> deviceIds)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in driver.Elements("HardwareID"))
        {
            string id = ((string)element).Trim().ToUpperInvariant();
            if (id.Length is 0 or > 200 || id.Any(c => char.IsWhiteSpace(c) || c == '*'))
            {
                continue;
            }

            if (id.Contains('\\', StringComparison.Ordinal))
            {
                if (seen.Add(id))
                {
                    result.Add(id);
                }

                continue;
            }

            foreach (string full in deviceIds.Where(d => LenovoIds.Contains(d, id)))
            {
                if (seen.Add(full))
                {
                    result.Add(full.ToUpperInvariant());
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The package EXE: <c>Files/Installer/File</c> with a plain <c>.exe</c> name in the descriptor's folder and its
    /// SHA-256 (Lenovo calls the field <c>CRC</c>; it is SHA-256, checked against downloaded packages). Null unless the
    /// descriptor's <c>ExtractCommand</c> is exactly <c>&lt;name&gt; /VERYSILENT /DIR=%PACKAGEPATH% /EXTRACT="YES"</c>.
    /// <para>
    /// WHY: DYDUŚ runs the package (elevated) only to unpack it, with those switches. That form says it is Lenovo's
    /// modified Inno Setup, which unpacks with <c>/EXTRACT=YES</c>. A package made another way (another packager, a
    /// plain setup, stock Inno Setup without <c>/EXTRACT</c>) could ignore the switch and silently install itself,
    /// so it is not offered. The command line itself is never run.
    /// </para>
    /// </summary>
    private static PackageDownload? Download(XElement root, Uri descriptor)
    {
        var files = root.Element("Files")?.Element("Installer")?.Elements("File").ToList() ?? [];
        if (files.Count != 1)
        {
            return null;
        }

        string name = ((string?)files[0].Element("Name"))?.Trim() ?? "";
        string hex = ((string?)files[0].Element("CRC"))?.Trim() ?? "";
        if (!IsPlainName(name, ".exe") || !IsSha256(hex)
            || !IsLenovoExtractor((string?)root.Element("ExtractCommand"), name))
        {
            return null;
        }

        return new PackageDownload(new Uri(descriptor, name), name, Convert.FromHexString(hex), null);
    }

    /// <summary>The package's readme, a page in the descriptor's folder: <c>Files/Readme/File</c>. Null when there is none.</summary>
    private static Uri? Readme(XElement root, Uri descriptor)
    {
        string name = ((string?)root.Element("Files")?.Element("Readme")?.Element("File")?.Element("Name"))?.Trim() ?? "";
        return IsPlainName(name, ".html") ? new Uri(descriptor, name) : null;
    }

    /// <summary>WHY: the name is put behind the folder's address, and must not lead anywhere else.</summary>
    private static bool IsPlainName(string name, string extension) =>
        name.Length is > 0 and <= 64 && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !name.StartsWith('.');

    private static bool IsLenovoExtractor(string? command, string name)
    {
        string[] tokens = command?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) ?? [];
        return tokens.Length == 4 && tokens[0].Equals(name, StringComparison.OrdinalIgnoreCase)
            && tokens.Skip(1).Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(_extractSwitches, StringComparer.OrdinalIgnoreCase);
    }

    private static readonly string[] _extractSwitches = ["/DIR=%PACKAGEPATH%", "/EXTRACT=\"YES\"", "/VERYSILENT"];

    private static string? Title(XElement root)
    {
        var descs = root.Element("Title")?.Elements("Desc").ToList() ?? [];
        var desc = descs.FirstOrDefault(d => string.Equals((string?)d.Attribute("id"), "EN", StringComparison.OrdinalIgnoreCase)) ?? descs.FirstOrDefault();
        return ((string?)desc)?.Trim() is { Length: > 0 } t ? t : null;
    }

    private static DateOnly? Date(string? value) =>
        DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    /// <summary>An HTTPS URL on <see cref="Host"/> with a plain path ending in <paramref name="extension"/>; else null.</summary>
    private static Uri? LenovoUri(string? value, string extension)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase) || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || !uri.AbsolutePath.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string[] parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts.All(p => p is not ("." or "..") && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            ? uri
            : null;
    }

    private static bool IsSha256(string hex) => hex.Length == 64 && hex.All(char.IsAsciiHexDigit);
}
