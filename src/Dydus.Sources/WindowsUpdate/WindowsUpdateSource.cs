using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Sources.WindowsUpdate;

/// <summary>
/// Windows Update Agent, the first source: one search returns the drivers Windows Update offers this PC,
/// with no per-device requests and no quota. Only valid for the PC DYDUŚ runs on (not for a saved dump).
/// </summary>
public sealed class WindowsUpdateSource : IDriverSource
{
    public const string SourceName = DriverCandidate.WindowsUpdateSourceName;

    private readonly Func<CancellationToken, Task<IReadOnlyList<WuaDriverUpdate>>> _search;
    private readonly Lock _lock = new();
    private Task<IReadOnlyList<WuaDriverUpdate>>? _updates;

    public WindowsUpdateSource()
        : this(WuaSearcher.SearchAsync)
    {
    }

    internal WindowsUpdateSource(Func<CancellationToken, Task<IReadOnlyList<WuaDriverUpdate>>> search)
    {
        _search = search;
    }

    public string Name => SourceName;

    private readonly List<string> _skippedTitles = [];

    /// <summary>
    /// Offers for devices asked about so far that were dropped for lack of a version or date in the title
    /// (e.g. "LeMobile - Other hardware - Android ADB Interface").
    /// </summary>
    public IReadOnlyList<string> SkippedTitles
    {
        get
        {
            lock (_lock)
            {
                return [.. _skippedTitles];
            }
        }
    }

    private readonly List<string> _extensionTitles = [];

    /// <summary>Offers for devices asked about so far that are extensions, not drivers (see <see cref="UpdateTitle.IsExtension"/>).</summary>
    public IReadOnlyList<string> ExtensionTitles
    {
        get
        {
            lock (_lock)
            {
                return [.. _extensionTitles];
            }
        }
    }

    /// <summary>Runs the single search. <see cref="FindCandidatesAsync"/> starts it too; awaiting this first just front-loads the wait.</summary>
    public Task SearchAsync(CancellationToken cancellationToken) => UpdatesAsync(cancellationToken);

    /// <summary>
    /// Everything Windows Update has for the device: also what is not newer than its driver, what has no version, and add-ons.
    /// WHY more than <see cref="FindCandidatesAsync"/>: here it is about what Windows Update may install by itself.
    /// </summary>
    public async Task<IReadOnlyList<WindowsUpdateDriver>> UpdatesForAsync(Device device, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        var updates = await UpdatesAsync(cancellationToken).ConfigureAwait(false);
        return [.. Matching(updates, device).Select(u => new WindowsUpdateDriver(u.UpdateId, u.Title, u.IsHidden))];
    }

    /// <summary>
    /// Hides updates in Windows Update itself, so that it does not install them on its own, or shows them there again.
    /// Needs an elevated process.
    /// </summary>
    /// <returns>The IDs of the updates that are now as asked.</returns>
    /// <exception cref="SourceException">Windows Update refused, or did not answer.</exception>
    public static Task<IReadOnlyList<string>> SetHiddenAsync(IReadOnlyList<string> updateIds, bool hidden, CancellationToken cancellationToken) =>
        WuaSearcher.SetHiddenAsync(updateIds, hidden, cancellationToken);

    private static IEnumerable<WuaDriverUpdate> Matching(IReadOnlyList<WuaDriverUpdate> updates, Device device)
    {
        var ids = DriverRanker.UsableIds(device);
        return updates.Where(u => u.HardwareIds.Any(h => ids.Contains(h, StringComparer.OrdinalIgnoreCase)));
    }

    private Task<IReadOnlyList<WuaDriverUpdate>> UpdatesAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return _updates ??= _search(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<DriverCandidate>> FindCandidatesAsync(Device device, TargetPlatform platform, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(platform);

        var updates = await UpdatesAsync(cancellationToken).ConfigureAwait(false);
        var candidates = new List<DriverCandidate>();

        // WHY match here: WUA also offers drivers for devices that are not plugged in right now (phantoms),
        // and those are not part of the check.
        // WHY without the replaced ones: Windows Update itself would only offer the newer one.
        var replaced = updates.SelectMany(u => u.Replaces).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var update in Matching(updates, device).Where(u => !replaced.Contains(u.UpdateId)))
        {
            bool extension = UpdateTitle.IsExtension(update.Title);
            if (!extension && ToCandidate(update, platform) is { } candidate)
            {
                candidates.Add(candidate);
                continue;
            }

            lock (_lock)
            {
                var skipped = extension ? _extensionTitles : _skippedTitles;
                if (!skipped.Contains(update.Title))
                {
                    skipped.Add(update.Title);
                }
            }
        }

        return candidates;
    }

    /// <summary>Null when the title carries no version: without one "newer" can't be proven, so it's never offered.</summary>
    internal static DriverCandidate? ToCandidate(WuaDriverUpdate update, TargetPlatform platform)
    {
        if (VersionFromTitle(update.Title) is not { } version || update.Date is not { } date)
        {
            return null;
        }

        return new DriverCandidate
        {
            Source = SourceName,
            Id = update.UpdateId,
            Title = update.Title,
            Version = version,
            Date = date,
            Provider = update.Provider,
            Manufacturer = update.Manufacturer,
            Class = update.Class,
            // WHY the running platform: Windows Update only returns updates applicable to this PC, so the
            // architecture and OS build already match. The ranker still checks IDs and versions.
            Architectures = [platform.Architecture],
            MinOsBuild = platform.Build,
            HardwareIds = update.HardwareIds,
        };
    }

    /// <summary>WUA has no version property, so the version comes from the title.</summary>
    internal static DriverVersion? VersionFromTitle(string title) => UpdateTitle.Version(title);
}
