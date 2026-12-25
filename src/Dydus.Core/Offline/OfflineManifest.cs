using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dydus.Core.Drivers;

namespace Dydus.Core.Offline;

/// <summary>How a package is kept in the offline folder.</summary>
public enum OfflinePackageKind
{
    /// <summary>The Microsoft Update Catalog's CAB as downloaded (signed by Microsoft as a whole).</summary>
    Cab,

    /// <summary>
    /// A PC maker's package, unpacked on the PC that downloaded it. WHY unpacked there: some makers' packages unpack only
    /// by running their own program, and the PC without internet must never run a program read from a USB stick; an
    /// unpacked package is installed only through INFs covered by Microsoft's WHQL signature.
    /// </summary>
    Folder,
}

/// <summary>A file of a package in the offline folder.</summary>
/// <param name="Path">Relative to the package's folder, '/'-separated.</param>
/// <param name="Sha256">Lowercase hex. WHY: a damaged copy on the stick is caught before anything is unpacked; trust
/// still comes from the signatures, which are checked again on the PC that installs.</param>
public sealed record OfflineFile(string Path, string Sha256, long Bytes);

/// <summary>A driver package downloaded for a device of the saved list.</summary>
public sealed record OfflinePackage
{
    public required OfflinePackageKind Kind { get; init; }

    /// <summary>The package's folder, relative to the offline folder, e.g. <c>packages/3</c>.</summary>
    public required string Folder { get; init; }

    public required IReadOnlyList<OfflineFile> Files { get; init; }

    /// <summary>The device it was downloaded for, as the list named it (only shown; install matches by hardware ID).</summary>
    public required string DeviceName { get; init; }

    /// <summary>The device is a network adapter (<see cref="NetworkAdapters.IsNetworkAdapter"/>).</summary>
    public bool NetworkAdapter { get; init; }

    public required OfflineCandidate Candidate { get; init; }
}

/// <summary>The source's description of a package, as <see cref="DriverCandidate"/> has it, in plain JSON types.</summary>
public sealed record OfflineCandidate
{
    public required string Source { get; init; }
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Version { get; init; }

    /// <summary><c>yyyy-MM-dd</c>.</summary>
    public required string Date { get; init; }

    /// <summary>See <see cref="DriverCandidate.DateIsRelease"/>. Missing in folders written before it existed, which have none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DateIsRelease { get; init; }

    public string? Provider { get; init; }
    public string? Manufacturer { get; init; }
    public string? Class { get; init; }
    public IReadOnlyList<string> Architectures { get; init; } = [];
    public int? MinOsBuild { get; init; }
    public IReadOnlyList<string> HardwareIds { get; init; } = [];
    /// <summary>See <see cref="DriverCandidate.ExactIds"/>. Missing in folders written before it existed, which have none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExactIds { get; init; }

    public long? SizeBytes { get; init; }

    /// <summary>The PC maker's download it came from; null for the Microsoft Update Catalog.</summary>
    public string? DownloadUrl { get; init; }

    public string? DownloadFileName { get; init; }

    public static OfflineCandidate From(DriverCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return new()
        {
            Source = candidate.Source,
            Id = candidate.Id,
            Title = candidate.Title,
            Version = candidate.Version.ToString(),
            Date = candidate.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DateIsRelease = candidate.DateIsRelease,
            Provider = candidate.Provider,
            Manufacturer = candidate.Manufacturer,
            Class = candidate.Class,
            Architectures = candidate.Architectures,
            MinOsBuild = candidate.MinOsBuild,
            HardwareIds = candidate.HardwareIds,
            ExactIds = candidate.ExactIds,
            SizeBytes = candidate.SizeBytes,
            DownloadUrl = candidate.Download?.Url.AbsoluteUri,
            DownloadFileName = candidate.Download?.FileName,
        };
    }

    /// <summary>
    /// The candidate again. A maker's download comes back with its URL and file name only: nothing is downloaded from
    /// the folder, and a non-null <see cref="DriverCandidate.Download"/> is what marks a maker's package.
    /// </summary>
    /// <exception cref="InvalidDataException">The version, date or URL can't be read.</exception>
    public DriverCandidate ToCandidate()
    {
        if (DriverVersion.ParseOrNull(Version) is not { } version)
        {
            throw new InvalidDataException($"'{Version}' is not a driver version.");
        }

        if (!DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new InvalidDataException($"'{Date}' is not a date.");
        }

        PackageDownload? download = null;
        if (DownloadUrl is not null)
        {
            if (!Uri.TryCreate(DownloadUrl, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || DownloadFileName is null)
            {
                throw new InvalidDataException($"'{DownloadUrl}' is not an HTTPS download.");
            }

            download = new PackageDownload(url, DownloadFileName, null, null);
        }

        return new()
        {
            Source = Source,
            Id = Id,
            Title = Title,
            Version = version,
            Date = date,
            DateIsRelease = DateIsRelease,
            Provider = Provider,
            Manufacturer = Manufacturer,
            Class = Class,
            Architectures = Architectures,
            MinOsBuild = MinOsBuild,
            HardwareIds = HardwareIds,
            ExactIds = ExactIds,
            SizeBytes = SizeBytes,
            Download = download,
        };
    }
}

/// <summary>What the offline folder holds: the packages downloaded for one saved device list.</summary>
public sealed record OfflineManifest
{
    /// <summary>Bump when the JSON shape changes incompatibly. 2: <see cref="Cards"/>.</summary>
    public const int CurrentSchemaVersion = 2;

    /// <summary>
    /// What to write for a folder with these cards. WHY 1 without any: such a folder can still be used by a DYDUŚ from before the
    /// cards, and the one on the PC without internet is the harder one to replace.
    /// </summary>
    public static int SchemaVersionFor(IReadOnlyCollection<OfflineCard> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        return cards.Count > 0 ? CurrentSchemaVersion : 1;
    }

    public required int SchemaVersion { get; init; }

    /// <summary>When the packages were last added.</summary>
    public required DateTimeOffset CreatedUtc { get; init; }

    /// <summary>DYDUŚ version that downloaded them.</summary>
    public required string ToolVersion { get; init; }

    /// <summary>The <c>CreatedUtc</c> of the device list they were chosen for.</summary>
    public required DateTimeOffset ListCreatedUtc { get; init; }

    public required IReadOnlyList<OfflinePackage> Packages { get; init; }

    /// <summary>NVIDIA's and AMD's installers for graphics cards, the newest one last.</summary>
    /// <remarks>WHY not a default value: the JSON reader sets a property the file doesn't have to null, and version 1 has none.</remarks>
    public IReadOnlyList<OfflineCard> Cards { get => field ?? []; init; }

    /// <summary>How many drivers the folder holds.</summary>
    [JsonIgnore]
    public int Count => Packages.Count + Cards.Count;
}

/// <summary>
/// JSON for <see cref="OfflineManifest"/>, and its checks. WHY strict: the manifest is read from a USB stick on the
/// PC that installs, so anything in it may have been written by someone else; every path is checked before it is
/// used, and the sizes have limits.
/// </summary>
public static partial class OfflineManifestSerializer
{
    /// <summary>A manifest of a few hundred packages is well under 1 MB.</summary>
    public const long MaxManifestBytes = 16 * 1024 * 1024;

    public const int MaxPackages = 500;

    /// <summary>WHY this many: a PC maker's platform package unpacks to hundreds of files (one small INF per chip variant).</summary>
    public const int MaxFilesPerPackage = 10_000;

    /// <summary>The 4 GiB a FAT32 stick allows per file; real driver files are far smaller.</summary>
    public const long MaxFileBytes = 4L * 1024 * 1024 * 1024 - 1;

    /// <summary>WHY: Windows' classic path limit; the package's work folder adds its own prefix.</summary>
    internal const int MaxPathLength = 200;

    private static readonly OfflineJsonContext _context = new(new JsonSerializerOptions(OfflineJsonContext.Default.Options)
    {
        // Same reason as for dumps: '&' in hardware IDs stays readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static string Serialize(OfflineManifest manifest) =>
        JsonSerializer.Serialize(manifest, _context.OfflineManifest);

    /// <exception cref="InvalidDataException">Not a manifest this version can use; the message says why.</exception>
    public static OfflineManifest Deserialize(string json)
    {
        OfflineManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(json, _context.OfflineManifest);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The manifest is not valid JSON: {ex.Message}", ex);
        }

        if (manifest is null)
        {
            throw new InvalidDataException("The manifest is empty.");
        }

        if (manifest.SchemaVersion is < 1 or > OfflineManifest.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported manifest version {manifest.SchemaVersion} (expected {OfflineManifest.CurrentSchemaVersion} or older); use the same DYDUŚ version on both PCs.");
        }

        Validate(manifest);
        return manifest;
    }

    /// <exception cref="InvalidDataException">The file is too large or not a usable manifest.</exception>
    public static OfflineManifest ReadFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaxManifestBytes)
        {
            throw new InvalidDataException($"'{path}' is {stream.Length} bytes, larger than the {MaxManifestBytes} byte limit for a manifest.");
        }

        using var reader = new StreamReader(stream);
        return Deserialize(reader.ReadToEnd());
    }

    /// <summary>
    /// A path inside the folder: '/'-separated names, no empty part, no "." or "..", no character Windows doesn't allow
    /// in a name (<c>&lt;&gt;:"\|?*</c>, control characters), no leading or trailing space, no trailing dot, no device
    /// name (<c>CON</c>, <c>NUL</c>, <c>COM1</c>, ...), at most 200 characters. WHY each: ':' would name an alternate
    /// data stream, a trailing dot or space is dropped by Windows, and a device name opens the device instead of a
    /// file, so the path would mean something else than it says.
    /// </summary>
    public static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > MaxPathLength)
        {
            return false;
        }

        foreach (string part in path.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') || part.StartsWith(' ')
                || !SafeName().IsMatch(part) || IsDeviceName(part))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a file may be listed at <paramref name="path"/> inside the package folder
    /// <paramref name="packageFolder"/>: a safe relative path, and the two together within the length limit.
    /// </summary>
    public static bool IsSafePackageFile(string packageFolder, string path)
    {
        ArgumentNullException.ThrowIfNull(packageFolder);
        return IsSafeRelativePath(path) && packageFolder.Length + 1 + path.Length <= MaxPathLength;
    }

    private static bool IsDeviceName(string part)
    {
        string stem = part.Split('.')[0].TrimEnd();
        return stem.ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                && stem[3] is (>= '0' and <= '9') or '¹' or '²' or '³');
    }

    /// <summary>
    /// The checks a manifest read from a folder must pass. Also run before one is written, so a folder never gets a
    /// manifest its own reader would refuse.
    /// </summary>
    /// <exception cref="InvalidDataException">The manifest is not usable; the message says why.</exception>
    public static void Validate(OfflineManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Packages is null || manifest.ToolVersion is null)
        {
            throw new InvalidDataException("The manifest is incomplete.");
        }

        if (manifest.Count > MaxPackages)
        {
            throw new InvalidDataException($"The manifest lists {manifest.Count} packages, more than the {MaxPackages} allowed.");
        }

        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in manifest.Packages)
        {
            if (package?.Folder is null || package.Files is null || package.Candidate is null || package.DeviceName is null
                || !Enum.IsDefined(package.Kind))
            {
                throw new InvalidDataException("A package entry of the manifest is incomplete.");
            }

            if (package.Kind == OfflinePackageKind.Cab && package.Files.Count != 1)
            {
                throw new InvalidDataException($"The package in '{package.Folder}' lists {package.Files.Count} files.");
            }

            ValidateFiles(package.Folder, package.Files, folders);
            if (package.Candidate.Source is null || package.Candidate.Id is null || package.Candidate.Title is null
                || package.Candidate.HardwareIds is null || package.Candidate.Architectures is null)
            {
                throw new InvalidDataException($"The package in '{package.Folder}' has an incomplete description.");
            }

            // WHY: a CAB comes from the Microsoft Update Catalog and a maker's package is kept unpacked, so a download
            // address belongs to a Folder package only, and a Folder package always has one (it names its maker).
            if ((package.Kind == OfflinePackageKind.Folder) != (package.Candidate.DownloadUrl is not null))
            {
                throw new InvalidDataException($"The package in '{package.Folder}' does not match its kind.");
            }

            // WHY parsed here: a manifest that can't be turned into candidates fails as a whole, before any choice.
            _ = package.Candidate.ToCandidate();
        }

        foreach (var card in manifest.Cards)
        {
            if (card?.Folder is null || card.Files is null || card.DeviceName is null || card.Title is null || card.Version is null || card.CardIds is not { Count: > 0 })
            {
                throw new InvalidDataException("A graphics card entry of the manifest is incomplete.");
            }

            // WHY an .exe: NVIDIA's file is run as the installer, so nothing else may be in its place.
            if (card.Files.Count != 1 || card.Files[0]?.Path?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) != true)
            {
                throw new InvalidDataException($"The graphics driver in '{card.Folder}' is not one installer.");
            }

            ValidateFiles(card.Folder, card.Files, folders);
            _ = card.ToOffer();
        }
    }

    /// <summary>
    /// The checks of one package folder and its files, shared with the driver backup's manifest. The folder must not
    /// be in <paramref name="folders"/> yet and is added to it.
    /// </summary>
    /// <exception cref="InvalidDataException">A path, size or hash is not allowed.</exception>
    internal static void ValidateFiles(string folder, IReadOnlyList<OfflineFile> files, HashSet<string> folders)
    {
        if (!IsSafeRelativePath(folder) || !folders.Add(folder))
        {
            throw new InvalidDataException($"The package folder '{folder}' is not allowed.");
        }

        if (files.Count is 0 or > MaxFilesPerPackage)
        {
            throw new InvalidDataException($"The package in '{folder}' lists {files.Count} files.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (file?.Path is null || !IsSafePackageFile(folder, file.Path) || !names.Add(file.Path))
            {
                throw new InvalidDataException($"The file '{file?.Path}' in '{folder}' is not allowed.");
            }

            if (file.Sha256 is null || !Sha256Hex().IsMatch(file.Sha256) || file.Bytes is < 0 or > MaxFileBytes)
            {
                throw new InvalidDataException($"The file '{file.Path}' in '{folder}' has no valid hash or size.");
            }
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^[^<>:""\\|?*\x00-\x1f]+$")]
    private static partial System.Text.RegularExpressions.Regex SafeName();

    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial System.Text.RegularExpressions.Regex Sha256Hex();
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(OfflineManifest))]
internal sealed partial class OfflineJsonContext : JsonSerializerContext;
