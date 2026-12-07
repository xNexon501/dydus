using Dydus.Core;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Sources.Download;
using Dydus.Sources.Oem;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>Progress of checking an Acer driver pack.</summary>
public abstract record AcerPackEvent;

public sealed record AcerPackDownloadProgressed(DownloadProgress Progress) : AcerPackEvent;

/// <summary>The pack is downloaded and its MD5 matched; its INFs are being read.</summary>
public sealed record AcerPackReading : AcerPackEvent;

/// <summary>The drivers that are an update for this PC are being unpacked.</summary>
public sealed record AcerPackUnpacking : AcerPackEvent;

/// <summary>
/// An Acer driver pack, downloaded and checked against this PC's devices, with the drivers that are an update unpacked
/// into an admin-only work folder. <see cref="Updater.RunAsync(IReadOnlyList{DeviceUpdateCheck}, AcerPackCheck, TargetPlatform, HistoryFile, UpdateOptions, IProgress{UpdateEvent}?, Action{string}?, CancellationToken)"/>
/// installs from it. Dispose deletes the folder.
/// </summary>
public sealed class AcerPackCheck : IDisposable
{
    private readonly DirectoryInfo _work;

    internal AcerPackCheck(
        AcerPack pack,
        CheckRun run,
        DirectoryInfo work,
        string folder,
        IReadOnlyList<string> files,
        IReadOnlyList<PackageInf> infs,
        IReadOnlyDictionary<string, string> unreadable)
    {
        Pack = pack;
        Run = run;
        _work = work;
        Folder = folder;
        Files = files;
        Infs = infs;
        Unreadable = unreadable;
    }

    public AcerPack Pack { get; }

    /// <summary>The result per device, as a normal check gives it: an offer where an INF in the pack is an update.</summary>
    public CheckRun Run { get; }

    /// <summary>The unpacked drivers (only the folders of the offered INFs).</summary>
    internal string Folder { get; }

    /// <summary>Every unpacked file, relative to <see cref="Folder"/>.</summary>
    internal IReadOnlyList<string> Files { get; }

    internal IReadOnlyList<PackageInf> Infs { get; }

    internal IReadOnlyDictionary<string, string> Unreadable { get; }

    /// <summary>The work folder that holds the unpacked pack.</summary>
    public string WorkFolder => _work.FullName;

    /// <summary>Set when <see cref="WorkFolder"/> couldn't be deleted: the error.</summary>
    public string? DeleteError { get; private set; }

    public void Dispose()
    {
        try
        {
            _work.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DeleteError = ex.Message;
        }
    }
}

/// <summary>
/// Acer's SCCM driver packs: one CAB with the drivers of the whole model, 1.4-2.1 GB, unsigned, with only an MD5 in
/// Acer's catalog and no per-driver data. So the normal check can only say that a pack exists
/// (<see cref="CheckRun.AcerPack"/>), and checking it is an explicit step (<see cref="CheckAsync"/>). Nothing in a pack
/// is ever run: its INFs are installed the PnP way, and only when Microsoft's WHQL signature covers them.
/// </summary>
public static class AcerPacks
{
    /// <summary>WHY 4 GiB: the packs were 1.4-2.1 GB on 2026-12-04.</summary>
    private const long MaxPackBytes = 4L << 30;

    /// <summary>WHY: the INFs of a pack are small (504 INFs in the 5.4 GB TravelMate P614-53 pack).</summary>
    private const long MaxInfBytes = 256L << 20;

    /// <summary>
    /// The unpacked folders of the drivers that are an update. WHY 4 GiB: they are far smaller than the whole pack
    /// (graphics, firmware and applications make up most of it), but an audio driver folder alone was 1.4 GB.
    /// </summary>
    private const long MaxUnpackedBytes = 4L << 30;

    /// <summary>
    /// Free space that must be left after the download: as much as the second pass may unpack, so a full disk is
    /// reported before the long download, not as a broken pack after it.
    /// </summary>
    private const long ReserveBytes = MaxUnpackedBytes;

    /// <summary>WHY more than for a single driver package: a whole-model pack lists every file of every component (5863 in the TravelMate P614-53 pack).</summary>
    private const int MaxListedFiles = 50_000;

    private static readonly TimeSpan _downloadTimeout = TimeSpan.FromHours(3);

    /// <summary>Acer's driver pack for this PC's model on this Windows version, or null when it isn't an Acer PC Acer lists.</summary>
    /// <exception cref="Sources.SourceException">Acer's catalog couldn't be fetched or read.</exception>
    public static async Task<AcerPack?> FindAsync(SystemInfo system, TargetPlatform platform, Action<string>? log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(system);
        return OemMachine.From(system) is { Vendor: OemVendor.Acer } machine
            ? await AcerSource.FindPackAsync(machine.Id, platform, log, ct).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// Downloads <paramref name="pack"/> into an admin-only work folder, checks its MD5, reads its INFs, and for every
    /// device of <paramref name="dump"/> picks the one INF that is an update, by the same rules as any maker package.
    /// Only the folders of those INFs are unpacked. Needs an elevated process.
    /// </summary>
    /// <param name="history">For packs a device kept its driver with earlier (<see cref="MakerRefusal"/>); null when not readable.</param>
    /// <exception cref="PackageDownloadException">The download failed or the MD5 didn't match.</exception>
    /// <exception cref="PackageVerificationException">The pack can't be used.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public static async Task<AcerPackCheck> CheckAsync(
        AcerPack pack,
        HardwareDump dump,
        TargetPlatform platform,
        InstallHistory? history,
        IProgress<AcerPackEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(dump);
        ArgumentNullException.ThrowIfNull(platform);

        // WHY admin-only: the drivers are installed from here by this elevated process.
        var work = SecureDirectory.CreateUnique("work");
        try
        {
            string cab;
            using (var downloader = new PackageDownloader(AcerCatalog.Hosts, maxBytes: MaxPackBytes, totalTimeout: _downloadTimeout, reserveBytes: ReserveBytes))
            {
                var download = new PackageDownload(pack.Url, pack.FileName, null, null) { Md5 = pack.Md5 };
                var bytes = progress is null ? null : new Updater.InlineProgress<DownloadProgress>(p => progress.Report(new AcerPackDownloadProgressed(p)));
                log?.Invoke($"{AcerCatalog.SourceName}: downloading {pack.Url}");
                cab = await downloader.DownloadAsync(download, work.FullName, ct, bytes).ConfigureAwait(false);
            }

            var check = await Task.Run(() => Check(pack, cab, work, dump, platform, history, progress, log, ct), ct).ConfigureAwait(false);
            try
            {
                // WHY best effort: the check is done; a scanner still holding the CAB must not throw it away.
                File.Delete(cab);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Could not delete {cab}: {ex.Message}");
            }

            return check;
        }
        catch
        {
            try
            {
                work.Delete(recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Could not delete {work.FullName}: {ex.Message}");
            }

            throw;
        }
    }

    private static AcerPackCheck Check(
        AcerPack pack,
        string cab,
        DirectoryInfo work,
        HardwareDump dump,
        TargetPlatform platform,
        InstallHistory? history,
        IProgress<AcerPackEvent>? progress,
        Action<string>? log,
        CancellationToken ct)
    {
        // First pass: only the INFs, to learn which drivers are an update. WHY not the whole pack: it unpacks to
        // more than 5 GB, most of it graphics, firmware and applications that are never installed from here.
        progress?.Report(new AcerPackReading());
        string infDir = Directory.CreateDirectory(Path.Combine(work.FullName, "infs")).FullName;
        var infFiles = CabinetExtractor.ExtractSome(cab, infDir, f => f.EndsWith(".inf", StringComparison.OrdinalIgnoreCase), MaxInfBytes, ct, out var all, MaxListedFiles);
        var infs = PackageVerifier.ReadInfs(infDir, infFiles, platform, out _, OemPackage.MaxInfs);
        log?.Invoke($"{AcerCatalog.SourceName}: {all.Count} files, {infs.Count} readable INFs in {pack.FileName}");

        var (devices, gpus, components) = UpdateChecker.Checkable(dump.Devices);
        var template = Template(pack);
        var firstPass = devices.ToDictionary(d => d, d => (Choice: PackageCheck.ChooseUpdate(infs, all, d, template, platform, out string? why, out _), Reason: why));
        var tentative = firstPass.Values.Select(v => v.Choice).OfType<PackageChoice>().Select(c => c.Inf).Distinct().ToList();

        // Second pass: the folders of those INFs and of the INFs they copy along (CopyINF), plus every file they
        // name elsewhere in the pack (catalog, source files in a shared folder), nothing else.
        var byPath = infs.GroupBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var needed = tentative.SelectMany(i => Needed(i, byPath)).ToList();
        var folders = needed.Where(n => n.IsFolder).Select(n => n.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var single = needed.Where(n => !n.IsFolder).Select(n => n.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string packageDir = Directory.CreateDirectory(Path.Combine(work.FullName, "package")).FullName;
        IReadOnlyList<string> files = [];
        IReadOnlyList<PackageInf> packageInfs = [];
        IReadOnlyDictionary<string, string> unreadable = new Dictionary<string, string>();
        if (folders.Count > 0)
        {
            progress?.Report(new AcerPackUnpacking());
            files = CabinetExtractor.ExtractSome(cab, packageDir, f => single.Contains(f) || folders.Any(d => InFolder(f, d)), MaxUnpackedBytes, ct, out _, MaxListedFiles);
            packageInfs = PackageVerifier.ReadInfs(packageDir, files, platform, out unreadable, OemPackage.MaxInfs);
        }

        Directory.Delete(infDir, recursive: true);

        // WHY chosen again from what was unpacked: the install chooses from exactly these files, so an offer shown
        // here is one the install can take (a file outside the unpacked folders shows up now, not at install).
        var candidates = infs.Where(i => PackageCheck.CanBeTheDriver(i.Inf)).Select(i => i.AsCandidate(template, platform)).OfType<DriverCandidate>().ToList();
        var notes = new List<string>();
        var results = new List<DeviceResult>();
        foreach (var device in devices)
        {
            if (history is not null && MakerRefusal.Find(history.Entries, device, template) is { } earlier)
            {
                notes.Add($"{earlier.Source} for {device.DisplayName} not offered again: an earlier attempt kept the current driver {earlier.Old.Version} ({earlier.Message ?? "no reason recorded"}).");
                results.Add(new DeviceResult(device, DriverRanker.Check(device, platform, []), null, false));
                continue;
            }

            // WHY only the INF the first pass chose, over the whole pack: the second pass sees only the unpacked
            // folders, so a device the whole pack refused (two INFs are an update) could otherwise get one of them
            // because another device's folder was unpacked.
            var first = firstPass[device];
            var choice = PackageCheck.ChooseUpdate(packageInfs, files, device, template, platform, out string? reason, out _);
            if (first.Choice is { } chosen && choice is not null
                && string.Equals(choice.Inf.RelativePath, chosen.Inf.RelativePath, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new DeviceResult(device, DriverRanker.Check(device, platform, [choice.Offer.Candidate]), null, false));
                continue;
            }

            // No usable offer: up to date or not in the pack, unless the pack has an update the rules refuse
            // (two INFs for the device, a file missing), which is shown as that device's error.
            var check = DriverRanker.Check(device, platform, candidates);
            string why = first.Choice is null ? first.Reason ?? "no INF in the package is an update for this device"
                : reason ?? $"{choice!.Inf.RelativePath} would be chosen instead of {first.Choice.Inf.RelativePath}";
            results.Add(check.Best is null && first.Choice is null
                ? new DeviceResult(device, check, null, false)
                : new DeviceResult(device, null, $"Acer's driver pack can't be used for this device: {why}", false));
        }

        var run = new CheckRun(results, notes, WuaFailed: false, gpus, components) { AcerPack = pack };
        return new AcerPackCheck(pack, run, work, packageDir, files, packageInfs, unreadable);
    }

    /// <summary>
    /// The offer template for the pack's INFs: version, date, provider and IDs come from each INF. The ID names this
    /// release of the pack, for the history and <see cref="MakerRefusal"/>.
    /// </summary>
    internal static DriverCandidate Template(AcerPack pack) => new()
    {
        Source = AcerCatalog.SourceName,
        Id = pack.Id,
        Title = $"{pack.Model} driver pack ({pack.Date:yyyy-MM-dd})",
        Version = default,
        Date = pack.Date,
    };

    /// <summary>
    /// What the install of <paramref name="inf"/> needs from the pack, package-relative: its folder (with everything
    /// below it), its catalog and source files wherever they are, and the same for every INF it copies along.
    /// </summary>
    internal static IEnumerable<(string Path, bool IsFolder)> Needed(PackageInf inf, Dictionary<string, PackageInf> byPath)
    {
        foreach (var item in Own(inf))
        {
            yield return item;
        }

        IReadOnlyList<string> copied;
        try
        {
            copied = PackageVerifier.CopiedInfs(inf);
        }
        catch (PackageVerificationException)
        {
            // The install refuses such an INF anyway (it checks every CopyINF line again).
            yield break;
        }

        foreach (string path in copied)
        {
            if (byPath.TryGetValue(path, out var other))
            {
                foreach (var item in Own(other))
                {
                    yield return item;
                }
            }
            else
            {
                yield return (WindowsPath.DirectoryName(path), true);
            }
        }

        static IEnumerable<(string, bool)> Own(PackageInf inf)
        {
            yield return (WindowsPath.DirectoryName(inf.RelativePath), true);
            yield return (inf.RelativePath, false);
            if (inf.CatalogFile is { } catalog)
            {
                yield return (catalog, false);
            }

            foreach (string file in inf.SourceFiles)
            {
                yield return (file, false);
            }
        }
    }

    /// <summary>The file is in <paramref name="folder"/> or below it; the package root holds only its own files.</summary>
    internal static bool InFolder(string file, string folder) => folder.Length == 0
        ? !file.Contains('\\', StringComparison.Ordinal)
        : file.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
}
