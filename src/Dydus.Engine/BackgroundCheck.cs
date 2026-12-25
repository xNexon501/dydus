using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Inf;
using Dydus.Core.Settings;
using Dydus.Sources;
using Dydus.Sources.AppUpdate;

namespace Dydus.Engine;

/// <param name="Found">Driver and graphics card updates to notify, before the notification rules.</param>
/// <param name="Latest">The latest DYDUŚ release, or null when there is none or GitHub could not be asked.</param>
/// <param name="Notes">What failed along the way (sources, GitHub).</param>
/// <param name="Offline">
/// Neither Windows Update nor GitHub answered. WHY these two: they are asked on every PC and have nothing in common, so
/// when both fail it is the connection and not one of them.
/// </param>
/// <param name="Incomplete">Windows Update or a graphics card's vendor did not answer: there may be more than what was found.</param>
public sealed record BackgroundCheckResult(IReadOnlyList<FoundUpdate> Found, AppRelease? Latest, IReadOnlyList<string> Notes, bool Offline = false, bool Incomplete = false);

/// <summary>
/// The check the scheduled task runs, as the user without admin rights: the same sources as "Scan my PC", read-only.
/// What it leaves out: the install history (admin-only, so an update an earlier attempt showed is no update may be
/// notified; the app's own check leaves it out), the Acer driver pack (a 2 GB download) and devices
/// the catalog is too busy for (no waiting for it).
/// </summary>
public static class BackgroundCheck
{
    public static async Task<BackgroundCheckResult> RunAsync(AppSettings settings, NotificationText text, Action<string>? log, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(text);
        var dump = UpdateChecker.TakeDump();
        var notes = new List<string>();
        var found = new List<FoundUpdate>();
        bool windowsUpdateFailed = false;
        bool sourceFailed = false;
        if (TargetPlatform.FromSystemInfo(dump.System) is { } platform)
        {
            var run = await UpdateChecker.CheckAsync(dump, platform, fromDump: false, history: null, progress: null, log, ct).ConfigureAwait(false);
            notes.AddRange(run.Notes);
            windowsUpdateFailed = run.WuaFailed;
            sourceFailed = run.WuaFailed || run.Failures.Count > 0;
            found.AddRange(Drivers(run, settings, text));
        }
        else
        {
            notes.Add("This Windows architecture is not supported: drivers not checked.");
        }

        var channels = new GpuChannels(settings.NvidiaChannel, settings.AmdChannel);
        var cards = await GpuChecker.CheckAsync(dump.Devices, channels, history: null, log, ct).ConfigureAwait(false);
        notes.AddRange(cards.Where(c => c.Error is not null).Select(c => $"{c.Gpu.Device.DisplayName}: {c.Error}"));
        found.AddRange(GraphicsCards(cards, text));

        AppRelease? latest = null;
        bool releaseFailed = false;
        try
        {
            using var releases = new AppReleaseSource(log);
            latest = await releases.GetLatestAsync(ct).ConfigureAwait(false);
        }
        catch (SourceException ex)
        {
            notes.Add($"Release check failed: {ex.Message}");
            releaseFailed = true;
        }

        return new BackgroundCheckResult(
            found,
            latest,
            notes,
            Offline: windowsUpdateFailed && releaseFailed,
            Incomplete: sourceFailed || cards.Any(c => c.Error is not null));
    }

    /// <summary>
    /// The driver updates the app would select by default (<see cref="ResultSections.SelectedByDefault"/>). WHY that
    /// rule: "Show updates" ticks the notified rows, so a notification must never check what the app itself leaves
    /// unchecked (ignored updates, storage controllers while the storage switch is off).
    /// </summary>
    internal static IEnumerable<FoundUpdate> Drivers(CheckRun run, AppSettings settings, NotificationText text) =>
        run.Results
            .Where(r => ResultSections.Classify(r, settings) is { } section && ResultSections.SelectedByDefault(section, settings))
            .Select(r => new FoundUpdate(FoundKind.Driver, r.Device.InstanceId, text.NameOf(PackageNames.NamingOf(r.Device, r.Check!.Best!.Candidate)), r.Check.Best.Candidate.Version.ToString()));

    /// <summary>Graphics cards with an offer the Graphics card tab would let the user install.</summary>
    internal static IEnumerable<FoundUpdate> GraphicsCards(IEnumerable<GpuCheck> cards, NotificationText text) =>
        cards
            .Where(c => c.HasUpdate)
            .Select(c => new FoundUpdate(FoundKind.GraphicsCard, c.Gpu.Device.InstanceId, CardName(c.Gpu, text), c.Offer!.Version));

    private static string CardName(GpuDevice gpu, NotificationText text) =>
        GpuUpdateRule.HasNoVendorDriver(gpu.Device)
            ? text.NamelessCard(gpu.Vendor switch { GpuVendor.Nvidia => "NVIDIA", GpuVendor.Amd => "AMD", _ => "Intel" })
            : gpu.Device.DisplayName;

    /// <summary>The running DYDUŚ version, for comparing with releases (the informational version, without build metadata).</summary>
    public static AppVersion RunningVersion => AppVersion.Parse(ProductInfo.Version) ?? new AppVersion(0, 0, 0, []);
}
