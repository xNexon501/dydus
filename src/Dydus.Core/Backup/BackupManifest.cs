using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dydus.Core.Offline;

namespace Dydus.Core.Backup;

/// <summary>
/// The layout of a driver backup folder: <c>DYDUS-backup-2026-12-11\manifest.json</c>, <c>packages\&lt;n&gt;\</c> (one
/// folder per driver package) and <c>README.txt</c>.
/// </summary>
public static class BackupFolder
{
    /// <summary>WHY ASCII: FAT32 sticks and any Windows language.</summary>
    public const string Prefix = "DYDUS-backup-";

    public const string ManifestFile = "manifest.json";

    public const string PackagesFolder = "packages";

    public const string ReadmeFile = "README.txt";

    /// <summary>
    /// The folder name of the <paramref name="attempt"/>-th backup of a day: <c>DYDUS-backup-2026-12-11</c>, then
    /// <c>DYDUS-backup-2026-12-11-2</c>. WHY numbered: a new backup never replaces an earlier one.
    /// </summary>
    public static string Name(DateOnly date, int attempt = 1)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        string name = Prefix + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return attempt == 1 ? name : string.Create(CultureInfo.InvariantCulture, $"{name}-{attempt}");
    }
}

/// <summary>An add-on package (extension INF or software component) saved with the driver it belongs to.</summary>
public sealed record BackupAddon
{
    /// <summary>The package's folder, relative to the backup folder, e.g. <c>packages/4</c>.</summary>
    public required string Folder { get; init; }

    /// <summary>The package's INF, relative to its folder.</summary>
    public required string Inf { get; init; }

    public required IReadOnlyList<OfflineFile> Files { get; init; }
}

/// <summary>A driver package copied out of the driver store.</summary>
public sealed record BackupPackage
{
    /// <summary>The package's folder, relative to the backup folder, e.g. <c>packages/3</c>.</summary>
    public required string Folder { get; init; }

    /// <summary>The package's INF, relative to its folder.</summary>
    public required string Inf { get; init; }

    public required IReadOnlyList<OfflineFile> Files { get; init; }

    /// <summary>The device it was saved for (only shown; the restore matches by hardware ID).</summary>
    public required string DeviceName { get; init; }

    public bool NetworkAdapter { get; init; }

    /// <summary>What the package's INF says about itself. Only a proposal: the restore reads the signed INF again.</summary>
    public required OfflineCandidate Candidate { get; init; }

    public IReadOnlyList<BackupAddon> Addons { get; init; } = [];
}

public sealed record BackupManifest
{
    /// <summary>Bump when the JSON shape changes incompatibly.</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>The only <see cref="Kind"/>; tells a backup from the manifest of a folder for a PC without internet.</summary>
    public const string BackupKind = "driver-backup";

    public required string Kind { get; init; }

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public required DateTimeOffset CreatedUtc { get; init; }

    /// <summary>DYDUŚ version that made the backup.</summary>
    public required string ToolVersion { get; init; }

    /// <summary>Maker and model of the PC, so a person can tell two backups apart.</summary>
    public string? PcModel { get; init; }

    public required IReadOnlyList<BackupPackage> Packages { get; init; }
}

/// <summary>
/// JSON for <see cref="BackupManifest"/>, and its checks. WHY as strict as the offline folder's: the backup lies on a
/// USB stick or another drive, so anything in it may have been changed since.
/// </summary>
public static class BackupManifestSerializer
{
    private static readonly BackupJsonContext _context = new(new JsonSerializerOptions(BackupJsonContext.Default.Options)
    {
        // Same reason as for dumps: '&' in hardware IDs stays readable.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static string Serialize(BackupManifest manifest) =>
        JsonSerializer.Serialize(manifest, _context.BackupManifest);

    /// <exception cref="InvalidDataException">Not a manifest this version can use; the message says why.</exception>
    public static BackupManifest Deserialize(string json)
    {
        BackupManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(json, _context.BackupManifest);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The folder's manifest is not a driver backup's: {ex.Message}", ex);
        }

        if (manifest?.Kind != BackupManifest.BackupKind)
        {
            throw new InvalidDataException("The folder is not a driver backup.");
        }

        if (manifest.SchemaVersion != BackupManifest.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported backup version {manifest.SchemaVersion} (expected {BackupManifest.CurrentSchemaVersion}); use a newer DYDUŚ version.");
        }

        Validate(manifest);
        return manifest;
    }

    /// <exception cref="InvalidDataException">The file is too large or not a usable manifest.</exception>
    public static BackupManifest ReadFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > OfflineManifestSerializer.MaxManifestBytes)
        {
            throw new InvalidDataException($"'{path}' is {stream.Length} bytes, larger than the {OfflineManifestSerializer.MaxManifestBytes} byte limit for a manifest.");
        }

        using var reader = new StreamReader(stream);
        return Deserialize(reader.ReadToEnd());
    }

    /// <summary>The checks a manifest must pass when read. Also run before one is written.</summary>
    /// <exception cref="InvalidDataException">The manifest is not usable; the message says why.</exception>
    public static void Validate(BackupManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.Packages is null || manifest.ToolVersion is null)
        {
            throw new InvalidDataException("The manifest is incomplete.");
        }

        // WHY add-ons shared by two drivers are saved twice rather than referenced: every folder then belongs to
        // exactly one package, and the folder check below stays simple.
        long count = manifest.Packages.Sum(p => 1L + (p?.Addons?.Count ?? 0));
        if (count > OfflineManifestSerializer.MaxPackages)
        {
            throw new InvalidDataException($"The manifest lists {count} packages, more than the {OfflineManifestSerializer.MaxPackages} allowed.");
        }

        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in manifest.Packages)
        {
            if (package?.Folder is null || package.Inf is null || package.Files is null || package.DeviceName is null
                || package.Addons is null || package.Candidate is not { Source: not null, Id: not null, Title: not null, HardwareIds: not null, Architectures: not null })
            {
                throw new InvalidDataException("A package entry of the manifest is incomplete.");
            }

            ValidateFolder(package.Folder, package.Inf, package.Files, folders);
            foreach (var addon in package.Addons)
            {
                if (addon?.Folder is null || addon.Inf is null || addon.Files is null)
                {
                    throw new InvalidDataException($"An add-on of the package in '{package.Folder}' is incomplete.");
                }

                ValidateFolder(addon.Folder, addon.Inf, addon.Files, folders);
            }

            if (package.Candidate.DownloadUrl is not null)
            {
                throw new InvalidDataException($"The package in '{package.Folder}' names a download, which a backup never has.");
            }

            // WHY parsed here: a manifest that can't be turned into candidates fails as a whole, before any choice.
            _ = package.Candidate.ToCandidate();
        }
    }

    private static void ValidateFolder(string folder, string inf, IReadOnlyList<OfflineFile> files, HashSet<string> folders)
    {
        OfflineManifestSerializer.ValidateFiles(folder, files, folders);
        if (!inf.EndsWith(".inf", StringComparison.OrdinalIgnoreCase) || !files.Any(f => string.Equals(f.Path, inf, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException($"The package in '{folder}' does not list its INF '{inf}'.");
        }
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(BackupManifest))]
internal sealed partial class BackupJsonContext : JsonSerializerContext;
