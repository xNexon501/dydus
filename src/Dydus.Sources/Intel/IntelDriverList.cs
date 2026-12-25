using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.Gpu;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Intel;

/// <summary>A driver package Intel lists for this Windows.</summary>
/// <param name="Id">Intel's number of the release, e.g. "932829". A newer release has another one.</param>
/// <param name="Released">The day Intel published it. The list names no date of the driver inside.</param>
/// <param name="Page">Intel's own page about it.</param>
/// <param name="MinOsBuild">The oldest Windows Intel lists the file for.</param>
public sealed record IntelListing(
    string Id,
    string Title,
    DateOnly Released,
    PackageDownload Download,
    long? SizeBytes,
    Uri? Page,
    int MinOsBuild,
    IReadOnlyList<IntelListedDriver> Drivers);

/// <summary>One driver of a package, for the devices <paramref name="Patterns"/> name.</summary>
/// <param name="Class">"Bluetooth", "Networking", "Display" or "ComputeAccelerator".</param>
/// <param name="Patterns">As Intel writes them: an ID without its bus, with <c>*</c> for any characters (<c>VEN_8086&amp;DEV_2725&amp;SUBSYS_*8086</c>).</param>
/// <param name="ExactIds">The patterns are the IDs of the INF inside, see <see cref="DriverCandidate.ExactIds"/>.</param>
public sealed record IntelListedDriver(string Class, DriverVersion Version, IReadOnlyList<string> Patterns, bool ExactIds = false);

/// <summary>
/// Intel's list of its newest drivers, the one Intel Driver &amp; Support Assistant reads. Taken from it: Wi-Fi, Bluetooth, graphics and
/// the NPU. Intel doesn't document the list; it is read as served on 2026-12-14 (trimmed copy in tests/fixtures/intel). Anything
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

    /// <summary>Releases of Windows 10 the list names in its own way. The others are called as in the catalog ("22h2").</summary>
    private static readonly Dictionary<string, string> _codeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["th1"] = "1507",
        ["th2"] = "1511",
        ["rs1"] = "1607",
        ["rs2"] = "1703",
        ["rs3"] = "1709",
        ["rs4"] = "1803",
        ["rs5"] = "1809",
        ["19h1"] = "1903",
        ["19h2"] = "1909",
        ["20h1"] = "2004",
    };

    /// <summary>In the hardware IDs of an NPU (PCI class "processing accelerator"). Windows gives it a device class only with its driver.</summary>
    private const string AcceleratorClass = "&CC_1200";

    private static readonly Guid _net = RealtekLan.NetClass;
    private static readonly Guid _bluetooth = new("e0cbf06c-cd8b-4647-bb8a-263b43f0f974");

    /// <summary>
    /// Whether the PC has a device the list may have a driver for: Intel's Bluetooth on USB, or an Intel Wi-Fi or Bluetooth
    /// adapter or an NPU on PCI. WHY also a PCI device without a class: it gets that from its driver, and has none on a fresh
    /// Windows. Not graphics cards: they are checked by themselves.
    /// </summary>
    public static bool MayList(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.HardwareIds.Any(id => id.StartsWith(@"USB\VID_8087&", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return (device.ClassGuid is null || device.ClassGuid == _net || device.ClassGuid == _bluetooth
                || device.HardwareIds.Any(id => id.Contains(AcceleratorClass, StringComparison.OrdinalIgnoreCase)))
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
    /// The Wi-Fi, Bluetooth, graphics and NPU packages for <paramref name="platform"/>. Left out: everything else in the list (wired
    /// network, Killer, programs), beta versions, and files that are not one of Intel's own setups for these (graphics before 2022).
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

        string windows = platform.Build >= WindowsVersion.FirstWindows11Build ? Windows11 : "windows-10-";
        var packages = new List<IntelListing>();
        try
        {
            using var document = JsonDocument.Parse(json.Span.StartsWith("\uFEFF"u8) ? json[3..] : json);
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (PackageOf(entry, windows, platform) is { } package)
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
        return packages.Count > 0 ? packages : throw new SourceException("Intel's driver list has no driver DYDUŚ can read.");
    }

    /// <summary>
    /// An error when the list has no driver at all of the kind <paramref name="device"/> needs, else null. WHY: Intel always has some.
    /// None means that it calls its files something else now, and "nothing newer" would be wrong. Not on Windows 10, which Intel will
    /// stop making drivers for one day, and not for an NPU.
    /// </summary>
    /// <param name="packages">The packages for <paramref name="platform"/>.</param>
    public static SourceException? KindIsGone(Device device, IReadOnlyList<IntelListing> packages, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(platform);
        string? kind = platform.WindowsNumber < 11 || !string.Equals(platform.Architecture, "amd64", StringComparison.OrdinalIgnoreCase) ? null
            : device.ClassGuid == _bluetooth ? "Bluetooth"
            : device.ClassGuid == _net ? "Networking"
            : GpuDevices.IsGpu(device) ? "Display"
            : null;
        return kind is null || packages.Any(p => p.Drivers.Any(d => d.Class == kind))
            ? null
            : new SourceException($"Intel's driver list has no {kind} driver DYDUŚ can read any more.");
    }

    /// <summary>
    /// What the list has for <paramref name="device"/>. WHY the device's own IDs on a Wi-Fi or Bluetooth candidate: Intel names the chip
    /// only (<c>VID_8087&amp;PID_0032</c>), while the INF inside lists the exact revisions, and a general ID would count as a less specific
    /// match than the installed driver's. The INF decides before anything is installed. WHY not for graphics and the NPU: there the list
    /// has the INF's own IDs (compared on four packages, 2026-12-25), so a general driver is known as one before 900 MB are downloaded.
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
                var ids = driver.ExactIds
                    ? device.HardwareIds.Concat(device.CompatibleIds).Where(id => driver.Patterns.Any(p => id.Equals(@"PCI\" + p, StringComparison.OrdinalIgnoreCase))).ToList()
                    : device.HardwareIds.Where(id => driver.Patterns.Any(p => Matches(p, id))).ToList();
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
                        MinOsBuild = package.MinOsBuild,
                        HardwareIds = ids,
                        ExactIds = driver.ExactIds,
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

    private static IntelListing? PackageOf(JsonElement entry, string windows, TargetPlatform platform)
    {
        if (Bool(entry, "IsBeta") != false
            || !entry.TryGetProperty("Id", out var number) || !number.TryGetInt64(out long id) || id <= 0
            || !DateTimeOffset.TryParse(Text(entry, "DisplayReleaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var released)
            || FileFor(entry, windows, platform) is not { } file)
        {
            return null;
        }

        var drivers = Items(entry, "Components").Select(c => DriverOf(c, windows, file)).OfType<IntelListedDriver>().ToList();
        if (drivers.Count == 0)
        {
            return null;
        }

        string title = Text(entry, "Name") is { } name && TitleOf(name) is { Length: > 0 } clean ? clean : file.Download.FileName;
        return new IntelListing(
            id.ToString(CultureInfo.InvariantCulture),
            title,
            DateOnly.FromDateTime(released.UtcDateTime),
            file.Download,
            file.Size,
            Uri.TryCreate(Text(entry, "Url"), UriKind.Absolute, out var page) && IsOn(page, PageHost) ? page : null,
            file.MinOsBuild,
            drivers);
    }

    /// <summary>"Intel® 11th – 14th Gen Processor Graphics - Windows*" as DYDUŚ writes it: no footnote star, no Windows, a plain hyphen.</summary>
    private static string TitleOf(string name)
    {
        const string windows = " - Windows";
        string title = name.Replace('\u2013', '-').Trim().TrimEnd('*').TrimEnd();
        return title.EndsWith(windows, StringComparison.Ordinal) ? title[..^windows.Length] : title;
    }

    private enum Kind
    {
        Wireless,
        Graphics,
        Npu,
    }

    private const string NpuFile = "npu_win_";

    private const string Windows11 = "windows-11-";

    private const string Bits64 = "-64";

    /// <summary>
    /// What Intel's own setups are called. WHY by name: the same kind of entry also has the Killer suites and other programs, which are
    /// packed in another way.
    /// </summary>
    private static Kind? KindOf(string file) =>
        !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !file.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? null
        : file.StartsWith("BT-", StringComparison.OrdinalIgnoreCase) || file.StartsWith("WiFi-", StringComparison.OrdinalIgnoreCase) ? Kind.Wireless
        : file.StartsWith("gfx_win_", StringComparison.OrdinalIgnoreCase) ? Kind.Graphics
        : file.StartsWith(NpuFile, StringComparison.OrdinalIgnoreCase) ? Kind.Npu
        : null;

    private sealed record ListedFile(Kind Kind, PackageDownload Download, long? Size, int MinOsBuild);

    private static ListedFile? FileFor(JsonElement entry, string windows, TargetPlatform platform)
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

            string name = url.Segments[^1];
            if (KindOf(name) is { } kind)
            {
                // WHY SignerOnly with a hash: SHA-1 only shows a damaged download. The trust comes from Intel's signature on the file and
                // Microsoft's on the driver inside.
                // WHY not even that for the NPU: Intel replaced the file on 2026-12-22 and left the old hash in the list. The signature
                // covers the whole file, so a damaged one is still refused.
                long? size = file.TryGetProperty("Size", out var bytes) && bytes.TryGetInt64(out long s) && s > 0 ? s : null;
                return new ListedFile(kind, new PackageDownload(url, name, null, kind == Kind.Npu ? null : Convert.FromHexString(hash)) { SignerOnly = true }, size, MinBuild(file, windows, platform));
            }
        }

        return null;
    }

    /// <summary>
    /// The first build of the oldest release in the file's list, e.g. "windows-11-23h2-64". A release this Windows has not reached
    /// counts as the next build, so that the package is known and not offered.
    /// </summary>
    private static int MinBuild(JsonElement file, string windows, TargetPlatform platform) => Items(file, "OperatingSystems")
        .Select(os => os.ValueKind == JsonValueKind.String ? os.GetString()! : "")
        .Where(os => IsRelease(os, windows))
        .Select(os => os[windows.Length..^Bits64.Length])
        .Min(release => CatalogProducts.FirstBuild(windows == Windows11 ? 11 : 10, _codeNames.GetValueOrDefault(release, release), platform) ?? platform.Build + 1);

    private static IntelListedDriver? DriverOf(JsonElement component, string windows, ListedFile file)
    {
        string? cls = (file.Kind, Text(component, "Category")) switch
        {
            (Kind.Wireless, "Bluetooth") => "Bluetooth",
            (Kind.Wireless, "Wireless") => "Networking",
            (Kind.Graphics, "Graphics") => "Display",
            (Kind.Npu, "OtherDrivers") => "ComputeAccelerator",
            _ => null,
        };

        // WHY from the file's name: the list has no version for the NPU. The INF inside has the same one.
        string? listed = Text(component, "Version")
            ?? (file.Kind == Kind.Npu ? Path.GetFileNameWithoutExtension(file.Download.FileName)[NpuFile.Length..] : null);
        if (cls is null
            || Text(component, "DetectionType") != "Default"
            || !DriverVersion.TryParse(listed, out var version)
            || (Items(component, "OperatingSystemOverrides").Count > 0 && !IsFor(component, "OperatingSystemOverrides", windows)))
        {
            return null;
        }

        var patterns = Items(component, "DetectionValues")
            .Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "")
            .Where(v => v.Length is > 0 and <= 200)
            .ToList();
        return patterns.Count > 0 ? new IntelListedDriver(cls, version, patterns, ExactIds: file.Kind != Kind.Wireless) : null;
    }

    private static bool IsFor(JsonElement element, string property, string windows) =>
        Items(element, property).Any(os => os.ValueKind == JsonValueKind.String
            && os.GetString() is { } name
            && IsRelease(name, windows));

    private static bool IsRelease(string name, string windows) =>
        name.StartsWith(windows, StringComparison.OrdinalIgnoreCase)
        && name.EndsWith(Bits64, StringComparison.Ordinal)
        && name.Length > windows.Length + Bits64.Length;

    private static bool IsOn(Uri uri, string host) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase);

    private static List<JsonElement> Items(JsonElement element, string property) =>
        element.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray()] : [];

    private static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? Bool(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
}
