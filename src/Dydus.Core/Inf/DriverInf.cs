using System.Globalization;
using Dydus.Core.Drivers;

namespace Dydus.Core.Inf;

/// <summary>A manufacturer entry: <c>%strkey%=models-section-name[,TargetOSVersion]...</c>.</summary>
public sealed record InfManufacturer(string Name, string ModelsSection, IReadOnlyList<TargetOsDecoration> Decorations);

/// <summary>A models entry: <c>device-description=install-section-name[,hw-id][,compatible-id...]</c>.</summary>
/// <param name="ModelsSection">Full (decorated) name of the section the entry came from.</param>
/// <param name="DeviceIds">The entry's hardware ID followed by its compatible IDs, empty fields removed.</param>
public sealed record InfModel(
    string Manufacturer,
    string Description,
    string InstallSection,
    string ModelsSection,
    IReadOnlyList<string> DeviceIds)
{
    /// <summary>
    /// IDs of devices the install section leaves out although <see cref="DeviceIds"/> covers them (<c>ExcludeID</c>), e.g. one
    /// laptop model with a chip the driver supports everywhere else.
    /// </summary>
    public IReadOnlyList<string> ExcludedIds { get; init; } = [];
}

/// <summary>The driver-relevant view of an INF: [Version] data and the device IDs it supports.</summary>
public sealed class DriverInf
{
    private DriverInf(InfFile file)
    {
        File = file;
    }

    public InfFile File { get; }

    /// <summary><c>Signature</c> is <c>$Windows NT$</c> or <c>$Chicago$</c>. Windows rejects any other INF.</summary>
    public bool HasValidSignature { get; private init; }

    public string? Provider { get; private init; }

    public string? Class { get; private init; }

    public Guid? ClassGuid { get; private init; }

    /// <summary>
    /// <c>ExtensionId</c> of an extension INF (<c>Class = Extension</c>): the GUID shared by every version of one
    /// extension. Null for any other INF.
    /// </summary>
    public Guid? ExtensionId { get; private init; }

    public DateOnly? DriverDate { get; private init; }

    public DriverVersion? DriverVersion { get; private init; }

    public IReadOnlyList<InfManufacturer> Manufacturers { get; private init; } = [];

    public static DriverInf Load(string path) => FromFile(InfFile.Load(path));

    public static DriverInf FromFile(InfFile file)
    {
        ArgumentNullException.ThrowIfNull(file);

        string? signature = Get(file, "Version", "Signature");
        string? driverVer = null;
        string? driverVersion = null;
        if (file.GetEntry("Version", "DriverVer") is { } dv)
        {
            driverVer = dv.Value(0) is { } d ? file.Expand(d) : null;
            driverVersion = dv.Value(1) is { } v ? file.Expand(v) : null;
        }

        return new DriverInf(file)
        {
            HasValidSignature = signature is not null
                && (signature.Equals("$Windows NT$", StringComparison.OrdinalIgnoreCase)
                    || signature.Equals("$Chicago$", StringComparison.OrdinalIgnoreCase)),
            Provider = Get(file, "Version", "Provider"),
            Class = Get(file, "Version", "Class"),
            ClassGuid = Guid.TryParse(Get(file, "Version", "ClassGuid"), out var guid) ? guid : null,
            ExtensionId = Guid.TryParse(Get(file, "Version", "ExtensionId"), out var extension) ? extension : null,
            DriverDate = ParseDate(driverVer),
            DriverVersion = Drivers.DriverVersion.ParseOrNull(driverVersion),
            Manufacturers = ReadManufacturers(file),
        };
    }

    /// <summary>
    /// The models Windows would consider on <paramref name="platform"/>: for each manufacturer, the
    /// decorated models section it would pick (or none when no decoration applies).
    /// </summary>
    public IReadOnlyList<InfModel> GetModels(TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        var models = new List<InfModel>();
        var excluded = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var mfg in Manufacturers)
        {
            string? section = SelectModelsSection(mfg, platform);
            if (section is null)
            {
                continue;
            }

            foreach (var line in File.GetSection(section))
            {
                if (line.Key is null || line.Value(0) is not { } install)
                {
                    continue;
                }

                var ids = line.Values.Skip(1)
                    .Select(File.Expand)
                    .Where(id => id.Length > 0)
                    .ToList();
                if (ids.Count == 0)
                {
                    continue;
                }

                if (!excluded.TryGetValue(install, out var without))
                {
                    without = ExcludedIds(InstallSection(File, install, platform));
                    excluded[install] = without;
                }

                models.Add(new InfModel(mfg.Name, File.Expand(line.Key), install, section, ids) { ExcludedIds = without });
            }
        }

        return models;
    }

    /// <summary>
    /// The install section Windows uses for a model line: the one decorated with the architecture
    /// (<c>Section005.NTamd64</c>), else <c>.NT</c>, else the name as written (INF DDInstall section, Microsoft Learn).
    /// </summary>
    internal static string InstallSection(InfFile file, string name, TargetPlatform platform)
    {
        foreach (string candidate in (string[])[$"{name}.NT{platform.Architecture}", $"{name}.NT"])
        {
            if (file.HasSection(candidate))
            {
                return candidate;
            }
        }

        return name;
    }

    /// <summary>
    /// The <c>ExcludeID</c> entries of an install section. WHY only of the section itself and not of those it includes:
    /// Windows reads the directive nowhere else (INF DDInstall section, Microsoft Learn).
    /// </summary>
    private IReadOnlyList<string> ExcludedIds(string installSection) =>
        [.. File.GetSection(installSection)
            .Where(l => string.Equals(l.Key?.Trim(), "ExcludeID", StringComparison.OrdinalIgnoreCase))
            .SelectMany(l => l.Values)
            .Select(v => File.Expand(v).Trim())
            .Where(id => id.Length > 0)];

    /// <summary>
    /// Every hardware and compatible ID in any models section, for any platform. For telling "this INF doesn't know
    /// the device at all" from "it knows it, but not on this Windows": only <see cref="GetModels"/> decides a match.
    /// </summary>
    public IReadOnlySet<string> AllDeviceIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mfg in Manufacturers)
        {
            foreach (string section in mfg.Decorations.Select(d => $"{mfg.ModelsSection}.{d.Text}").Prepend(mfg.ModelsSection))
            {
                foreach (var line in File.GetSection(section))
                {
                    if (line.Key is not null)
                    {
                        ids.UnionWith(line.Values.Skip(1).Select(File.Expand).Where(id => id.Length > 0));
                    }
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// WHY no fallback to the undecorated section on 64-bit: Windows only uses an architecture-less
    /// models section on x86, so offering it elsewhere would claim a match Windows won't install.
    /// </summary>
    internal static string? SelectModelsSection(InfManufacturer mfg, TargetPlatform platform)
    {
        if (mfg.Decorations.Count == 0)
        {
            return platform.Architecture.Equals("x86", StringComparison.OrdinalIgnoreCase) ? mfg.ModelsSection : null;
        }

        var best = mfg.Decorations
            .Where(d => d.AppliesTo(platform))
            .OrderByDescending(d => d.Specificity)
            .FirstOrDefault();
        if (best is not null)
        {
            return $"{mfg.ModelsSection}.{best.Text}";
        }

        // Decorations listed but none applies: on x86 the undecorated section still serves older systems.
        return platform.Architecture.Equals("x86", StringComparison.OrdinalIgnoreCase) ? mfg.ModelsSection : null;
    }

    private static List<InfManufacturer> ReadManufacturers(InfFile file)
    {
        var result = new List<InfManufacturer>();
        foreach (var line in file.GetSection("Manufacturer"))
        {
            if (line.Key is null)
            {
                // "manufacturer-name" form: the name is also the models section name.
                if (line.Value(0) is { } name)
                {
                    result.Add(new InfManufacturer(file.Expand(name), name, []));
                }

                continue;
            }

            if (line.Value(0) is not { } models)
            {
                continue;
            }

            var decorations = line.Values.Skip(1)
                .Select(file.Expand)
                .Select(TargetOsDecoration.TryParse)
                .OfType<TargetOsDecoration>()
                .ToList();
            result.Add(new InfManufacturer(file.Expand(line.Key), file.Expand(models), decorations));
        }

        return result;
    }

    private static string? Get(InfFile file, string section, string key) =>
        file.GetEntry(section, key)?.Value(0) is { } raw ? file.Expand(raw) : null;

    private static DateOnly? ParseDate(string? text) =>
        DateOnly.TryParseExact(
            text?.Trim(),
            ["M/d/yyyy", "M-d-yyyy"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date)
            ? date
            : null;
}
