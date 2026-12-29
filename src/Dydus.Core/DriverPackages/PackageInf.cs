using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.DriverPackages;

/// <summary>What one INF of a downloaded package says about itself, read for the target platform.</summary>
/// <param name="RelativePath">The INF's path inside the package folder.</param>
/// <param name="CatalogFile">Package-relative path of the catalog the INF names for this platform, or null when it names none.</param>
/// <param name="SourceFiles">Package-relative paths of every file the INF's <c>[SourceDisksFiles]</c> sections list for this platform.</param>
/// <param name="HardwareIds">Hardware and compatible IDs of the models sections Windows would use on this platform.</param>
public sealed record PackageInf(
    string RelativePath,
    DriverInf Inf,
    string? CatalogFile,
    IReadOnlyList<string> SourceFiles,
    IReadOnlyList<string> HardwareIds)
{
    /// <summary>
    /// The models behind <see cref="HardwareIds"/>, only when at least one leaves devices out (<c>ExcludeID</c>); otherwise
    /// empty. WHY not always: a graphics package has thousands of them, and nothing else needs them.
    /// </summary>
    private IReadOnlyList<InfModel> Models { get; init; } = [];

    /// <summary>Reads catalog name, source files and IDs of <paramref name="inf"/> for <paramref name="platform"/>.</summary>
    /// <exception cref="InfFormatException">A file reference leaves the package folder.</exception>
    public static PackageInf Read(string relativePath, DriverInf inf, TargetPlatform platform)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        ArgumentNullException.ThrowIfNull(inf);
        ArgumentNullException.ThrowIfNull(platform);

        string infDir = WindowsPath.DirectoryName(Normalize(relativePath));
        var models = inf.GetModels(platform);
        string? catalog = CatalogFileFor(inf.File, platform) is { } cat ? PackagePath(infDir, cat) : null;
        return new PackageInf(Normalize(relativePath), inf, catalog, SourceFilesFor(inf.File, platform, infDir), Ids(models))
        {
            Models = models.Any(m => m.ExcludedIds.Count > 0) ? models : [],
        };
    }

    /// <summary>
    /// This INF as it counts for <paramref name="device"/>: without the entries that leave it out by name (<c>ExcludeID</c>).
    /// WHY by all of its IDs: the entry lists the chip, the exclusion names the exact PC model that has it, and Windows
    /// compares the exclusion with every hardware and compatible ID of the device.
    /// </summary>
    public PackageInf For(Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (Models.Count == 0)
        {
            return this;
        }

        var own = new HashSet<string>(device.HardwareIds.Concat(device.CompatibleIds), StringComparer.OrdinalIgnoreCase);
        var left = Models.Where(m => !m.ExcludedIds.Any(own.Contains)).ToList();
        return left.Count == Models.Count ? this : this with { HardwareIds = Ids(left) };
    }

    private static List<string> Ids(IEnumerable<InfModel> models) =>
        [.. models.SelectMany(m => m.DeviceIds).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// This INF as a ranker candidate. WHY build it from the INF and not reuse the source's candidate: the source's
    /// metadata came from a cache a standard user can write to, the INF is covered by the package signature. The
    /// architecture and OS build are those of the platform, because <see cref="DriverInf.GetModels"/> already chose
    /// the models sections Windows would use here (no models for this platform means no IDs, so no match).
    /// </summary>
    public DriverCandidate? AsCandidate(DriverCandidate offered, TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(offered);
        ArgumentNullException.ThrowIfNull(platform);
        if (Inf.DriverVersion is not { } version || Inf.DriverDate is not { } date)
        {
            return null;
        }

        return offered with
        {
            Version = version,
            Date = date,
            DateIsRelease = false,
            Provider = Inf.Provider,
            Class = Inf.Class,
            Architectures = [platform.Architecture],
            MinOsBuild = platform.Build,
            HardwareIds = HardwareIds,
            InfName = WindowsPath.FileName(RelativePath),
        };
    }

    /// <summary>
    /// Package-relative paths of the INFs this INF names in <c>CopyINF</c> directives, from any section. WHY all
    /// sections: Windows imports these other driver packages along with this one, so a superset errs on the side of
    /// checking more. Paths are relative to this INF's folder (the AMD display INF writes <c>.\amdxe\amdxe.inf</c>).
    /// </summary>
    /// <exception cref="InfFormatException">A path leaves the package folder.</exception>
    public IReadOnlyList<string> CopiedInfs()
    {
        string infDir = WindowsPath.DirectoryName(RelativePath);
        return [.. Inf.File.AllLines
            .Where(l => string.Equals(l.Key?.Trim(), "CopyINF", StringComparison.OrdinalIgnoreCase))
            .SelectMany(l => l.Values)
            .Select(v => Inf.File.Expand(v).Trim())
            .Where(v => v.Length > 0)
            .Select(v => PackagePath(infDir, v))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// <c>CatalogFile.NT&lt;arch&gt;</c>, then <c>CatalogFile.NT</c>, then <c>CatalogFile</c> from [Version], the order
    /// Windows uses (most specific decoration first).
    /// </summary>
    internal static string? CatalogFileFor(InfFile file, TargetPlatform platform)
    {
        foreach (string key in (string[])[$"CatalogFile.NT{platform.Architecture}", "CatalogFile.NT", "CatalogFile"])
        {
            if (file.GetEntry("Version", key)?.Value(0) is { } name)
            {
                return file.Expand(name);
            }
        }

        return null;
    }

    private static List<string> SourceFilesFor(InfFile file, TargetPlatform platform, string infDir)
    {
        // Disk IDs to their subfolder: SourceDisksNames(.arch) entries are "diskid = description[,tagfile[,unused[,path]]]".
        var disks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string section in (string[])["SourceDisksNames", $"SourceDisksNames.{platform.Architecture}"])
        {
            foreach (var line in file.GetSection(section))
            {
                if (line.Key is { } id)
                {
                    disks[id.Trim()] = line.Value(3) is { } path ? file.Expand(path) : "";
                }
            }
        }

        // SourceDisksFiles(.arch) entries are "filename = diskid[,subdir[,size]]". WHY the architecture's section first and
        // its file names skipped in the general one: Windows looks a file up in that order (Microsoft Learn, "INF
        // SourceDisksFiles Section"). INFs use it to name the x86 copy in the general section and the x64 one in
        // .amd64; asking for both would refuse a package that, rightly, holds only the x64 one.
        var files = new List<string>();
        var decorated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string section in (string[])[$"SourceDisksFiles.{platform.Architecture}", "SourceDisksFiles"])
        {
            bool general = section == "SourceDisksFiles";
            foreach (var line in file.GetSection(section))
            {
                if (line.Key is not { } name)
                {
                    continue;
                }

                string fileName = file.Expand(name).Trim();
                if (general && decorated.Contains(fileName))
                {
                    continue;
                }

                if (!general)
                {
                    decorated.Add(fileName);
                }

                string disk = line.Value(0) is { } d && disks.TryGetValue(d.Trim(), out var diskPath) ? diskPath : "";
                string subdir = line.Value(1) is { } s ? file.Expand(s) : "";
                files.Add(PackagePath(WindowsPath.Combine(infDir, Trim(disk)), WindowsPath.Combine(Trim(subdir), fileName)));
            }
        }

        return [.. files.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>A path inside the package, relative to its root. Anything that would leave the package throws.</summary>
    private static string PackagePath(string baseDir, string relative)
    {
        string raw = Normalize(WindowsPath.Combine(baseDir, Trim(relative)));

        // WHY drop "." and empty parts: disk paths like ".\" or "x64\.\" are common in real INFs and stay inside
        // the package. ".." is never resolved, it is refused.
        var parts = raw.Split('\\').Where(p => p is not ("" or ".")).ToArray();
        string combined = string.Join('\\', parts);
        if (combined.Length == 0 || Path.IsPathRooted(raw) || raw.Contains(':', StringComparison.Ordinal)
            || parts.Contains(".."))
        {
            throw new InfFormatException($"INF refers to a file outside the package: '{relative}'");
        }

        return combined;
    }

    private static string Trim(string path) => path.Trim().Trim('\\', '/');

    private static string Normalize(string path) => path.Replace('/', '\\').Trim('\\');
}
