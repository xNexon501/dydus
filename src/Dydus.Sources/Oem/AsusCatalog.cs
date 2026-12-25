using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.Gpu;

namespace Dydus.Sources.Oem;

/// <summary>
/// The driver list behind ASUS' own support pages: for one model and Windows version every file with its SHA-256 and, for
/// laptops, the version and date of the driver inside per hardware ID. ASUS' desktop boards are in it without hardware IDs, so there is
/// nothing to offer for them. ASUS doesn't document it; it is read as served on 2026-12-25 for eight laptops (trimmed copy in
/// tests/fixtures/asus). Anything unexpected is a <see cref="SourceException"/> or a skipped entry, never a guess.
/// </summary>
public static partial class AsusCatalog
{
    public const string SourceName = "ASUS";

    public const string ListHost = "www.asus.com";

    /// <summary>The list names its files without a host; this is the one ASUS' pages put in front of them.</summary>
    public const string DownloadHost = "dlcdnets.asus.com";

    public static readonly IReadOnlySet<string> Hosts = new HashSet<string>([ListHost, DownloadHost], StringComparer.OrdinalIgnoreCase);

    /// <summary>The longest of the eight answers was 1.9 MB.</summary>
    public const int MaxListBytes = 32 << 20;

    /// <summary>What a class of the list is called in Windows, where it says something about a device that has no driver yet.</summary>
    private static readonly Dictionary<string, string> _classes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Audio"] = "MEDIA",
        ["Chipset"] = "System",
        ["Pointing Device"] = "Mouse",
        ["Biometric Authentication"] = "Biometric",
    };

    /// <summary>The list for a model, e.g. "GA403UV". 52 and 45 are ASUS' numbers for 64-bit Windows 11 and 10.</summary>
    internal static Uri ListUri(string model, TargetPlatform platform)
    {
        string name = Uri.EscapeDataString(model);
        int windows = platform.Build >= WindowsVersion.FirstWindows11Build ? 52 : 45;
        return new Uri($"https://{ListHost}/support/webapi/ProductV2/GetPDDrivers?website=global&model={name}&cpu={name}&osid={windows}");
    }

    /// <summary>The candidates for <paramref name="model"/>, or null when ASUS lists nothing for it on this Windows.</summary>
    /// <exception cref="SourceException">The list could not be fetched or has another format than expected.</exception>
    public static Task<IReadOnlyList<DriverCandidate>?> FetchAsync(string model, TargetPlatform platform, Action<string>? log, CancellationToken ct) =>
        FetchAsync(model, platform, handler: null, log, ct);

    internal static async Task<IReadOnlyList<DriverCandidate>?> FetchAsync(string model, TargetPlatform platform, HttpMessageHandler? handler, Action<string>? log, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(model);
        ArgumentNullException.ThrowIfNull(platform);

        // ASUS has laptops with an ARM processor too. Their files were not looked at, so they are left alone.
        if (!string.Equals(platform.Architecture, "amd64", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        using var client = new VendorHttpClient(SourceName, Hosts, MaxListBytes, handler, log: log);
        return await client.GetAsync(ListUri(model, platform), json => Candidates(json, model, platform), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// One candidate per file and driver version in it, with the hardware IDs of that version. Null when the answer has nothing for the model. Left out:
    /// graphics drivers (graphics cards have their own update path), files without hardware IDs (programs, tools), add-ons and firmware
    /// (<see cref="NotADriver"/>), and files without a usable address or SHA-256.
    /// </summary>
    /// <exception cref="SourceException">Not the expected format, or the answer is about another model.</exception>
    internal static IReadOnlyList<DriverCandidate>? Candidates(string json, string model, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            using var document = JsonDocument.Parse(json);

            // An unknown model gets "FAIL" and no result, one without drivers for this Windows an empty list.
            if (!document.RootElement.TryGetProperty("Result", out var result))
            {
                throw new SourceException("ASUS' driver list has an unexpected format.");
            }

            if (result.ValueKind == JsonValueKind.Null || Items(result, "Obj").Count == 0)
            {
                return null;
            }

            // WHY checked: a list for another model would offer drivers that were made for that one.
            if (!string.Equals(Text(result, "Model")?.Trim(), model, StringComparison.OrdinalIgnoreCase))
            {
                throw new SourceException($"ASUS answered with the driver list of '{Text(result, "Model")}' for {model}.");
            }

            var candidates = new List<DriverCandidate>();
            foreach (var group in Items(result, "Obj"))
            {
                string name = Text(group, "Name")?.Trim() ?? "";
                if (!name.Equals("Graphics", StringComparison.OrdinalIgnoreCase))
                {
                    candidates.AddRange(Items(group, "Files").SelectMany(f => OfFile(f, name, platform)));
                }
            }

            return candidates;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new SourceException($"ASUS' driver list has an unexpected format: {ex.Message}", ex);
        }
    }

    private static IEnumerable<DriverCandidate> OfFile(JsonElement file, string group, TargetPlatform platform)
    {
        if (Text(file, "IsRelease") != "1"
            || !file.TryGetProperty("DownloadUrl", out var addresses) || addresses.ValueKind != JsonValueKind.Object
            || Download(Text(addresses, "Global"), Text(file, "sha256")) is not { } download)
        {
            return [];
        }

        string id = Path.GetFileNameWithoutExtension(download.FileName);
        string title = Text(file, "Title")?.Trim() is { Length: > 0 } t ? t : id;
        if (NotADriver().IsMatch(title))
        {
            return [];
        }

        return Items(file, "HardwareInfoList")
            .Select(DriverOf)
            .Where(d => d.Id.Length > 0)
            .GroupBy(d => (d.Version, d.Date))
            .Select(g => new DriverCandidate
            {
                Source = SourceName,
                Id = id,
                Title = title,
                Version = g.Key.Version,
                Date = g.Key.Date,
                Class = _classes.GetValueOrDefault(group, group),
                Architectures = [platform.Architecture],
                MinOsBuild = platform.Build >= WindowsVersion.FirstWindows11Build ? WindowsVersion.FirstWindows11Build : 10240,
                HardwareIds = [.. g.Select(d => d.Id).Distinct(StringComparer.OrdinalIgnoreCase)],
                SizeBytes = Size(Text(file, "FileSize")),
                Download = download,
            });
    }

    /// <summary>
    /// <paramref name="candidates"/>, all for <paramref name="device"/>, without the ones of another line (the first number of a version). When files with
    /// different titles name the device, only the title that also lists the installed driver's line counts. WHY: the versions of two titles don't
    /// belong to one series (Realtek's LAN drivers 10.x and 1168.x, a touchpad's 16.x and its number pad's 17.x), so the higher number
    /// would win without being newer. When no title is known to be the right one (no driver, or Windows' general one) and they have no line in
    /// common, none is offered: the other sources compare by what the driver itself says.
    /// </summary>
    public static IReadOnlyList<DriverCandidate> OwnLine(Device device, IReadOnlyList<DriverCandidate> candidates)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(candidates);
        var titles = candidates.GroupBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ToList();
        if (titles.Count < 2)
        {
            return candidates;
        }

        if (DriverVersion.ParseOrNull(device.Driver?.Version) is { } installed && !DriverRanker.RunsGeneric(device)
            && titles.Where(t => t.Any(c => c.Version.Major == installed.Major)).ToList() is { Count: > 0 } own)
        {
            return [.. own.SelectMany(t => t)];
        }

        bool shareALine = titles[0].Any(c => titles.All(t => t.Any(other => other.Version.Major == c.Version.Major)));
        return shareALine ? candidates : [];
    }

    /// <summary>
    /// Titles of files that are not the device's driver although they name its hardware ID: add-ons to it (extension INFs), and firmware. WHY
    /// by title: the list doesn't say it, and an add-on's higher number would hide the real driver (Wi-Fi 24.70 behind "Extension
    /// Driver" 40.25). Taken from 46 laptop models with the INFs of 65 packages read (2026-12-25): each package was one or the other, and
    /// these titles name all of the add-ons and none of the drivers, such as "Realtek Audio Driver (Support Xperi DTS APO)".
    /// </summary>
    [GeneratedRegex(@"\bextension\b|\bAPO driver\b|\bDolby Atmos\b|\bSmartAMP\b|\bVoice Assistant\b|\bSplendid\b|\bRetimer\b|\bfirmware\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex NotADriver();

    /// <summary>An empty ID for an entry that can't be used.</summary>
    private static (string Id, DriverVersion Version, DateOnly Date) DriverOf(JsonElement entry)
    {
        string id = Text(entry, "hardwareid")?.Trim() ?? "";
        return id.Length is > 0 and <= 200 && !id.Any(char.IsWhiteSpace)
            && DriverVersion.TryParse(Text(entry, "version"), out var version)
            && DateOnly.TryParseExact(Text(entry, "date"), "MM-dd-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? (id, version, date)
                : ("", default, default);
    }

    /// <summary>
    /// <c>/pub/ASUS/nb/Image/.../file.exe</c> becomes an address on <see cref="DownloadHost"/>. Null for anything else (a page of the
    /// Microsoft Store, a ZIP), for a path that isn't plain, or without a SHA-256.
    /// </summary>
    private static PackageDownload? Download(string? path, string? sha256)
    {
        string[] parts = path?.Trim().Split('/') ?? [];
        string hex = sha256?.Trim() ?? "";
        return parts.Length >= 4 && parts[0].Length == 0 && parts[1] == "pub"
            && parts.Skip(1).All(p => p.Length > 0 && p is not ("." or "..") && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            && parts[^1].Length <= 150 && parts[^1].EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && hex.Length == 64 && hex.All(char.IsAsciiHexDigit)
                ? new PackageDownload(new Uri($"https://{DownloadHost}{string.Join('/', parts)}"), parts[^1], Convert.FromHexString(hex), null)
                : null;
    }

    /// <summary>"12.43 MB" in bytes, only to show it; null when it is written in another way.</summary>
    private static long? Size(string? text)
    {
        string[] parts = text?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        int shift = parts.Length != 2 ? 0 : parts[1].ToUpperInvariant() switch { "KB" => 10, "MB" => 20, "GB" => 30, _ => 0 };
        return shift > 0 && double.TryParse(parts[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double number) && number is > 0 and < 100_000
            ? (long)(number * (1L << shift))
            : null;
    }

    private static List<JsonElement> Items(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray()] : [];

    private static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
