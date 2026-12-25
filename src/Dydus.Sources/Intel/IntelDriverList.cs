using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.Gpu;

namespace Dydus.Sources.Intel;

/// <summary>A Wi-Fi or Bluetooth package Intel lists for this Windows.</summary>
/// <param name="Id">Intel's number of the release, e.g. "932829". A newer release has another one.</param>
/// <param name="Released">The day Intel published it. The list names no date of the driver inside.</param>
/// <param name="Page">Intel's own page about it.</param>
public sealed record IntelListing(
    string Id,
    string Title,
    DateOnly Released,
    PackageDownload Download,
    long? SizeBytes,
    Uri? Page,
    IReadOnlyList<IntelListedDriver> Drivers);

/// <summary>One driver of a package, for the devices <paramref name="Patterns"/> name.</summary>
/// <param name="Class">"Bluetooth" or "Networking".</param>
/// <param name="Patterns">As Intel writes them: an ID without its bus, with <c>*</c> for any characters (<c>VEN_8086&amp;DEV_2725&amp;SUBSYS_*8086</c>).</param>
public sealed record IntelListedDriver(string Class, DriverVersion Version, IReadOnlyList<string> Patterns);

/// <summary>
/// Intel's list of its newest drivers, the one Intel Driver &amp; Support Assistant reads. Only Wi-Fi and Bluetooth are taken from it.
/// Intel doesn't document the list; it is read as served on 2026-12-14 (trimmed copy in tests/fixtures/intel). Anything
/// unexpected is a <see cref="SourceException"/> or a skipped entry, never a guess. The ZIP also holds Intel's own rule DLLs, which are never unpacked.
/// </summary>
public static class IntelDriverList
{
    public const string SourceName = "Intel";

    public const string ListHost = "dsadata.intel.com";

    public const string DownloadHost = "downloadmirror.intel.com";

    private const string PageHost = "www.intel.com";

    public static readonly Uri ListUri = new($"https://{ListHost}/data/en");

    public static readonly IReadOnlySet<string> Hosts = new HashSet<string>([ListHost, DownloadHost], StringComparer.OrdinalIgnoreCase);

    /// <summary>The ZIP was 150 KB on 2026-12-14.</summary>
    public const int MaxZipBytes = 8 << 20;

    /// <summary>The list inside was 0.4 MB.</summary>
    public const int MaxListBytes = 32 << 20;

    private const string ListFile = "software-configurations.json";

    /// <summary>In the hardware IDs of every wired PCI adapter. Wi-Fi has 80 there instead of 00.</summary>
    private const string WiredClass = "&CC_0200";

    /// <summary>WHY: a candidate needs a lowest build, and the list names releases of Windows, not builds. This is Windows 10's first.</summary>
    private const int FirstWindows10Build = 10240;

    private static readonly Guid _net = RealtekLan.NetClass;
    private static readonly Guid _bluetooth = new("e0cbf06c-cd8b-4647-bb8a-263b43f0f974");

    /// <summary>
    /// Whether the PC has a device the list may have a driver for: Intel's Bluetooth on USB, or an Intel Wi-Fi or Bluetooth
    /// adapter on PCI. WHY also a PCI device without a class: it gets that from its driver, and has none on a fresh Windows.
    /// </summary>
    public static bool MayList(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.HardwareIds.Any(id => id.StartsWith(@"USB\VID_8087&", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return (device.ClassGuid is null || device.ClassGuid == _net || device.ClassGuid == _bluetooth)
            && device.HardwareIds.Any(id => id.StartsWith(@"PCI\VEN_8086&", StringComparison.OrdinalIgnoreCase))
            && !device.HardwareIds.Any(id => id.Contains(WiredClass, StringComparison.OrdinalIgnoreCase));
    }

    /// <exception cref="SourceException">The list could not be fetched or has another format than expected.</exception>
    public static Task<IReadOnlyList<IntelListing>> FetchAsync(TargetPlatform platform, Action<string>? log, CancellationToken ct) =>
        FetchAsync(platform, handler: null, log, ct);

    internal static async Task<IReadOnlyList<IntelListing>> FetchAsync(TargetPlatform platform, HttpMessageHandler? handler, Action<string>? log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(platform);
        using var client = new VendorHttpClient("Intel", Hosts, MaxZipBytes, handler, log: log);
        return await client.GetBytesAsync(ListUri, (_, zip) => Parse(Unzip(zip), platform), ct).ConfigureAwait(false);
    }

    /// <summary>The list from the ZIP Intel serves.</summary>
    /// <exception cref="SourceException">Not a ZIP, no list in it, or one that is too large.</exception>
    internal static byte[] Unzip(byte[] zip)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            var entry = archive.GetEntry(ListFile) ?? throw new SourceException($"Intel's driver list has no {ListFile}.");
            using var content = entry.Open();
            using var list = new MemoryStream();
            byte[] chunk = new byte[81920];
            int read;

            // WHY counted here: the size in the ZIP's own directory is only what it says about itself.
            while ((read = content.Read(chunk)) > 0)
            {
                if (list.Length + read > MaxListBytes)
                {
                    throw new SourceException($"Intel's driver list is larger than {MaxListBytes} bytes.");
                }

                list.Write(chunk, 0, read);
            }

            return list.ToArray();
        }
        catch (InvalidDataException ex)
        {
            throw new SourceException($"Intel's driver list can't be read: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The Wi-Fi and Bluetooth packages for <paramref name="platform"/>. Left out: everything else in the list (graphics,
    /// wired network, Killer, programs), beta versions, and files that are not one of Intel's own Wi-Fi or Bluetooth setups.
    /// </summary>
    /// <exception cref="SourceException">Not the expected format, or nothing usable in it.</exception>
    public static IReadOnlyList<IntelListing> Parse(ReadOnlyMemory<byte> json, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);

        // The list has 64-bit Windows as "windows-11-25h2-64"; there is nothing in it for ARM.
        if (!string.Equals(platform.Architecture, "amd64", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        string windows = platform.Build >= WindowsVersion.FirstWindows11Build ? "windows-11-" : "windows-10-";
        var packages = new List<IntelListing>();
        try
        {
            using var document = JsonDocument.Parse(json.Span.StartsWith("\uFEFF"u8) ? json[3..] : json);
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (PackageOf(entry, windows) is { } package)
                {
                    packages.Add(package);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new SourceException($"Intel's driver list has an unexpected format: {ex.Message}", ex);
        }

        // WHY an error: Intel always has one. An empty answer would read as "nothing newer" after a change of the format.
        return packages.Count > 0 ? packages : throw new SourceException("Intel's driver list has no Wi-Fi or Bluetooth driver DYDUŚ can read.");
    }

    /// <summary>
    /// What the list has for <paramref name="device"/>. WHY the device's own IDs on the candidate: Intel names the chip only
    /// (<c>VID_8087&amp;PID_0032</c>), while the INF inside lists the exact revisions, and a general ID would count as a less specific match
    /// than the installed driver's. The INF decides before anything is installed.
    /// </summary>
    public static IReadOnlyList<DriverCandidate> For(Device device, IReadOnlyList<IntelListing> packages, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(platform);
        var found = new List<DriverCandidate>();
        foreach (var package in packages)
        {
            foreach (var driver in package.Drivers)
            {
                var ids = device.HardwareIds.Where(id => driver.Patterns.Any(p => Matches(p, id))).ToList();
                if (ids.Count > 0)
                {
                    found.Add(new DriverCandidate
                    {
                        Source = SourceName,
                        Id = package.Id,
                        Title = package.Title,
                        Version = driver.Version,
                        Date = package.Released,
                        DateIsRelease = true,
                        Provider = "Intel",
                        Class = driver.Class,
                        Architectures = [platform.Architecture],
                        MinOsBuild = platform.Build >= WindowsVersion.FirstWindows11Build ? WindowsVersion.FirstWindows11Build : FirstWindows10Build,
                        HardwareIds = ids,
                        SizeBytes = package.SizeBytes,
                        Download = package.Download,
                        ReleaseNotes = package.Page,
                    });
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Whether Intel's pattern names <paramref name="hardwareId"/> (with its bus): the same parts in the same order, and the ID
    /// may go on after them. <c>VEN_</c> is only on PCI, <c>VID_</c> only on USB.
    /// </summary>
    internal static bool Matches(string pattern, string hardwareId)
    {
        string bus = pattern.StartsWith("VEN_", StringComparison.OrdinalIgnoreCase) ? @"PCI\"
            : pattern.StartsWith("VID_", StringComparison.OrdinalIgnoreCase) ? @"USB\"
            : "";
        if (bus.Length == 0 || !hardwareId.StartsWith(bus, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] wanted = pattern.Split('&');
        string[] parts = hardwareId[bus.Length..].Split('&');

        // WHY at least two: one part would be every device of the maker.
        return wanted.Length >= 2 && parts.Length >= wanted.Length && wanted.Zip(parts).All(p => MatchesPart(p.First, p.Second));
    }

    /// <summary>One <c>*</c> at most, as in Intel's list; a part with more is not matched.</summary>
    private static bool MatchesPart(string pattern, string part)
    {
        int star = pattern.IndexOf('*', StringComparison.Ordinal);
        if (star < 0)
        {
            return pattern.Equals(part, StringComparison.OrdinalIgnoreCase);
        }

        var (start, end) = (pattern[..star], pattern[(star + 1)..]);
        return !end.Contains('*', StringComparison.Ordinal)
            && part.Length >= start.Length + end.Length
            && part.StartsWith(start, StringComparison.OrdinalIgnoreCase)
            && part.EndsWith(end, StringComparison.OrdinalIgnoreCase);
    }

    private static IntelListing? PackageOf(JsonElement entry, string windows)
    {
        if (Bool(entry, "IsBeta") != false
            || !entry.TryGetProperty("Id", out var number) || !number.TryGetInt64(out long id) || id <= 0
            || !DateTimeOffset.TryParse(Text(entry, "DisplayReleaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var released)
            || FileFor(entry, windows) is not { } file)
        {
            return null;
        }

        var drivers = Items(entry, "Components").Select(c => DriverOf(c, windows)).OfType<IntelListedDriver>().ToList();
        if (drivers.Count == 0)
        {
            return null;
        }

        string title = Text(entry, "Name")?.Trim().TrimEnd('*') is { Length: > 0 } name ? name : file.Download.FileName;
        return new IntelListing(
            id.ToString(CultureInfo.InvariantCulture),
            title,
            DateOnly.FromDateTime(released.UtcDateTime),
            file.Download,
            file.Size,
            Uri.TryCreate(Text(entry, "Url"), UriKind.Absolute, out var page) && IsOn(page, PageHost) ? page : null,
            drivers);
    }

    private static (PackageDownload Download, long? Size)? FileFor(JsonElement entry, string windows)
    {
        foreach (var file in Items(entry, "Files"))
        {
            string hash = Text(file, "Hash")?.Trim() ?? "";
            if (!IsFor(file, "OperatingSystems", windows)
                || hash.Length != 40 || !hash.All(char.IsAsciiHexDigit)
                || !Uri.TryCreate(Text(file, "Url"), UriKind.Absolute, out var url) || !IsOn(url, DownloadHost))
            {
                continue;
            }

            // WHY by name: the same kind of entry also has the Killer suites and other programs, which are packed in another way.
            string name = url.Segments[^1];
            if ((name.StartsWith("BT-", StringComparison.OrdinalIgnoreCase) || name.StartsWith("WiFi-", StringComparison.OrdinalIgnoreCase))
                && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                // WHY SignerOnly with a hash: SHA-1 only shows a damaged download. The trust comes from Intel's signature on the file and
                // Microsoft's on the driver inside.
                long? size = file.TryGetProperty("Size", out var bytes) && bytes.TryGetInt64(out long s) && s > 0 ? s : null;
                return (new PackageDownload(url, name, null, Convert.FromHexString(hash)) { SignerOnly = true }, size);
            }
        }

        return null;
    }

    private static IntelListedDriver? DriverOf(JsonElement component, string windows)
    {
        string? kind = Text(component, "Category") switch
        {
            "Bluetooth" => "Bluetooth",
            "Wireless" => "Networking",
            _ => null,
        };
        if (kind is null
            || Text(component, "DetectionType") != "Default"
            || !DriverVersion.TryParse(Text(component, "Version"), out var version)
            || (Items(component, "OperatingSystemOverrides").Count > 0 && !IsFor(component, "OperatingSystemOverrides", windows)))
        {
            return null;
        }

        var patterns = Items(component, "DetectionValues")
            .Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "")
            .Where(v => v.Length is > 0 and <= 200)
            .ToList();
        return patterns.Count > 0 ? new IntelListedDriver(kind, version, patterns) : null;
    }

    private static bool IsFor(JsonElement element, string property, string windows) =>
        Items(element, property).Any(os => os.ValueKind == JsonValueKind.String
            && os.GetString() is { } name
            && name.StartsWith(windows, StringComparison.OrdinalIgnoreCase)
            && name.EndsWith("-64", StringComparison.Ordinal));

    private static bool IsOn(Uri uri, string host) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase);

    private static List<JsonElement> Items(JsonElement element, string property) =>
        element.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray()] : [];

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? Bool(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
}
