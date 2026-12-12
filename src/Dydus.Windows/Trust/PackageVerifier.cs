using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Windows.Trust;

/// <summary>A package that passed every check, ready to install.</summary>
/// <param name="InfPath">Full path of the INF to install, inside the admin-only package folder.</param>
/// <param name="Offer">The offer as re-ranked from the INF itself.</param>
public sealed record VerifiedPackage(string InfPath, DriverOffer Offer, string PackageDirectory)
{
    /// <summary>
    /// Full paths of the verified INFs of the driver's add-ons (extension INFs, software components), each in its own
    /// admin-only folder. They go into the driver store before the driver is installed.
    /// </summary>
    public IReadOnlyList<string> AddonInfs { get; init; } = [];

    /// <summary>
    /// Not empty when only these add-ons (verified extension INFs) are installed and the device's driver stays;
    /// <see cref="InfPath"/> and <see cref="Offer"/> are then the first one's.
    /// </summary>
    public IReadOnlyList<(string InfPath, DriverOffer Offer)> Extensions { get; init; } = [];

    /// <summary>
    /// The extension INFs among <see cref="AddonInfs"/> that fit the device, to install on their own when Windows keeps
    /// the current driver: one that is only in the driver store is never applied.
    /// </summary>
    public IReadOnlyList<(string InfPath, DriverOffer Offer)> DriverExtensions { get; init; } = [];

    /// <summary>Add-ons that failed a check, with the reason. They are never used; the driver works without them.</summary>
    public IReadOnlyList<(string Inf, string Reason)> UnusableAddons { get; init; } = [];
}

/// <summary>
/// The full check of a downloaded CAB before installing it: the CAB's signature and signer, safe extraction, the INF
/// that fits the device (<see cref="PackageCheck"/>), the catalog's signature and signer, and catalog coverage of the
/// INF and every file it lists. Any failure throws and nothing of the package is used.
/// </summary>
public static class PackageVerifier
{
    /// <summary>WHY a limit: a package with hundreds of INFs is not a driver package, and each one is parsed.</summary>
    private const int MaxInfs = 64;

    /// <param name="packageDirectory">A new, empty, admin-only folder to extract into.</param>
    /// <exception cref="PackageVerificationException">Any check failed.</exception>
    public static VerifiedPackage Verify(
        string cabinetPath,
        string packageDirectory,
        Device device,
        DriverOffer offer,
        TargetPlatform platform,
        ExpectedSigner signer,
        bool acceptRevocationOffline = false)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(platform);
        ArgumentNullException.ThrowIfNull(signer);

        RequireSigner(SignatureVerifier.VerifyFile(cabinetPath, acceptRevocationOffline), signer, Path.GetFileName(cabinetPath));
        var files = CabinetExtractor.Extract(cabinetPath, packageDirectory);

        var infNames = files.Where(f => f.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)).ToList();
        if (infNames.Count is 0 or > MaxInfs)
        {
            throw new PackageVerificationException($"The package has {infNames.Count} INF files.");
        }

        var infs = new List<PackageInf>();
        var unreadable = new List<string>();
        foreach (string name in infNames)
        {
            try
            {
                infs.Add(PackageInf.Read(name, DriverInf.Load(Path.Combine(packageDirectory, name)), platform));
            }
            catch (InfFormatException ex)
            {
                // Another INF in the package may be the one for this device; an unreadable one is only fatal if
                // none fits (reported below).
                unreadable.Add($"{name}: {ex.Message}");
            }
        }

        var choice = PackageCheck.Choose(infs, files, device, offer, platform, out string? reason)
            ?? throw new PackageVerificationException(unreadable.Count == 0 ? reason! : $"{reason}; unreadable: {string.Join("; ", unreadable)}");

        VerifyCoverage(packageDirectory, choice.Inf, signer, acceptRevocationOffline);
        return new VerifiedPackage(Path.Combine(packageDirectory, choice.Inf.RelativePath), choice.Offer, packageDirectory);
    }

    /// <summary>
    /// Reads every INF among <paramref name="files"/> (relative to <paramref name="packageDirectory"/>). An INF that
    /// can't be read lands in <paramref name="unreadable"/> (path to reason); it fails the package only if it is one
    /// the install needs, which the caller decides.
    /// </summary>
    /// <exception cref="PackageVerificationException">No INF, or too many.</exception>
    /// <param name="maxInfs">More INFs than this refuse the package; the default fits catalog and GPU vendor packages.</param>
    public static IReadOnlyList<PackageInf> ReadInfs(string packageDirectory, IEnumerable<string> files, TargetPlatform platform, out IReadOnlyDictionary<string, string> unreadable, int maxInfs = MaxInfs)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(platform);
        var infNames = files.Where(f => f.EndsWith(".inf", StringComparison.OrdinalIgnoreCase)).ToList();
        if (infNames.Count == 0 || infNames.Count > maxInfs)
        {
            throw new PackageVerificationException($"The package has {infNames.Count} INF files.");
        }

        var infs = new List<PackageInf>(infNames.Count);
        var failed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in infNames)
        {
            try
            {
                infs.Add(PackageInf.Read(name, DriverInf.Load(Path.Combine(packageDirectory, name)), platform));
            }
            catch (InfFormatException ex)
            {
                failed[name.Replace('/', '\\')] = ex.Message;
            }
        }

        unreadable = failed;
        return infs;
    }

    /// <summary>
    /// Checks every INF Windows imports when <paramref name="chosen"/> is installed: the INF itself and the driver
    /// packages its CopyINF lines name, each covered by a catalog from <paramref name="signer"/>. WHY these and not
    /// every INF in the package: an INF nothing names (another architecture, a leftover) never reaches Windows and must
    /// not block the update. A CopyINF name with no file in the package is skipped: Windows can't import what isn't
    /// there (AMD's 26.11.2 display INF names amduw23e.inf, which the package doesn't have).
    /// </summary>
    /// <param name="infs">The package's readable INFs (<see cref="ReadInfs"/>).</param>
    /// <param name="files">Every file of the package, relative to <paramref name="packageDirectory"/>.</param>
    /// <param name="unreadable">The INFs <see cref="ReadInfs"/> couldn't read, with the reason.</param>
    /// <exception cref="PackageVerificationException">A named INF can't be read, names further packages itself, or isn't covered.</exception>
    public static void VerifyImported(
        string packageDirectory,
        PackageInf chosen,
        IReadOnlyList<PackageInf> infs,
        IReadOnlyCollection<string> files,
        IReadOnlyDictionary<string, string> unreadable,
        ExpectedSigner signer,
        CancellationToken ct,
        bool acceptRevocationOffline = false)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        ArgumentNullException.ThrowIfNull(infs);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(unreadable);
        var byPath = infs.ToDictionary(i => i.RelativePath, StringComparer.OrdinalIgnoreCase);
        var present = new HashSet<string>(files.Select(f => f.Replace('/', '\\')), StringComparer.OrdinalIgnoreCase);
        List<PackageInf> needed = [chosen];
        foreach (string copied in CopiedInfs(chosen).Where(present.Contains))
        {
            needed.Add(byPath.TryGetValue(copied, out var inf)
                ? inf
                : throw new PackageVerificationException($"{copied}, named by {chosen.RelativePath}: {unreadable.GetValueOrDefault(copied, "can't be read")}"));
        }

        foreach (var inf in needed)
        {
            ct.ThrowIfCancellationRequested();
            if (inf != chosen && CopiedInfs(inf).Count > 0)
            {
                // WHY refuse instead of following: Windows would import those too, unchecked.
                throw new PackageVerificationException($"{inf.RelativePath} brings further driver packages");
            }

            VerifyCoverage(packageDirectory, inf, signer, acceptRevocationOffline);
        }
    }

    /// <summary>The package paths an INF's CopyINF lines name.</summary>
    /// <exception cref="PackageVerificationException">A CopyINF line can't be read.</exception>
    public static IReadOnlyList<string> CopiedInfs(PackageInf inf)
    {
        ArgumentNullException.ThrowIfNull(inf);
        try
        {
            return inf.CopiedInfs();
        }
        catch (InfFormatException ex)
        {
            throw new PackageVerificationException($"{inf.RelativePath}: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// The INF's catalog is signed by <paramref name="signer"/> and covers the INF and every file the INF lists.
    /// WHY every file: Windows copies exactly these into the driver store, so nothing unsigned gets installed.
    /// </summary>
    /// <exception cref="PackageVerificationException">No catalog named, a bad signature, or a file the catalog doesn't cover.</exception>
    public static void VerifyCoverage(string packageDirectory, PackageInf inf, ExpectedSigner signer, bool acceptRevocationOffline = false)
    {
        ArgumentNullException.ThrowIfNull(inf);
        ArgumentNullException.ThrowIfNull(signer);
        if (inf.CatalogFile is null)
        {
            throw new PackageVerificationException($"{inf.RelativePath} names no catalog file, so it can't be signed");
        }

        string catalog = Path.Combine(packageDirectory, inf.CatalogFile);
        RequireSigner(SignatureVerifier.VerifyFile(catalog, acceptRevocationOffline), signer, inf.CatalogFile);
        foreach (string member in inf.SourceFiles.Prepend(inf.RelativePath))
        {
            var check = SignatureVerifier.VerifyCatalogMember(catalog, Path.Combine(packageDirectory, member), acceptRevocationOffline);
            if (!check.IsTrusted)
            {
                throw new PackageVerificationException($"{member} is not covered by {inf.CatalogFile}: {check.Describe()}");
            }

            // WHY check the signer here too: the catalog check verifies the catalog signature again, and both
            // must be the same expected signer.
            RequireSigner(check, signer, member);
        }
    }

    private static void RequireSigner(SignatureCheck check, ExpectedSigner signer, string what)
    {
        if (!check.IsTrusted)
        {
            throw new PackageVerificationException($"{what}: {check.Describe()}");
        }

        if (signer.Mismatch(check.Chain) is { } mismatch)
        {
            throw new PackageVerificationException($"{what}: {mismatch}");
        }
    }
}
