using System.ComponentModel;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Sources.Download;
using Dydus.Sources.Gpu;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>
/// One NVIDIA or AMD graphics card of a run: downloads the maker's installer into an admin-only work folder (or copies it there
/// from a folder the user picked) and checks its
/// signature and version in the background, then, when it is the card's turn, backs up the current drivers and installs the
/// display driver and the card's HDMI audio driver only. NVIDIA: the installer runs silently with just those two
/// components. AMD: the installer is not run; its driver INFs are unpacked and installed the PnP way
/// (<see cref="AmdDriverInstall"/>). The advanced options the user chose come last (<see cref="GpuOptionRun"/>).
/// </summary>
internal sealed class GpuCardInstall : ICardInstall, IAsyncDisposable
{
    /// <summary>Copies the installer into the admin-only folder <paramref name="work"/> and returns its path there.</summary>
    /// <param name="copied">See <see cref="PackageFolder.Read"/>.</param>
    internal delegate Task<string> CopyInstaller(string work, Action<long, long> copied, CancellationToken ct);

    private readonly GpuCheck _check;
    private readonly GpuDriverOffer _offer;
    private readonly HistoryFile _history;
    private readonly IReadOnlyList<GpuOption> _options;
    private readonly IProgress<UpdateEvent>? _progress;
    private readonly DirectoryInfo _run;

    /// <summary>Copies the installer out of a folder the user picked; null when it is downloaded.</summary>
    private readonly CopyInstaller? _copy;
    private readonly int _index;
    private readonly int _count;

    private Device _device;

    /// <summary>
    /// The checked installer, held open (others may read, nobody may write or delete) until the install has finished: the
    /// file that runs is the file that was checked.
    /// </summary>
    private FileStream? _pin;
    private bool _pcf;
    private AmdPlan? _amd;
    private (InstallResult Result, string Message)? _refused;

    /// <summary>AMD: the other card of the model that the package is no update for, and why; nothing goes in then.</summary>
    private (Device Card, string Why)? _keepsItsDriver;
    private bool _keepFolder;

    /// <summary>The refusal is about this card as it is now, not about the package.</summary>
    private string? _cardProblem;

    /// <summary>The other cards of the run that this install is for too, and what came of it for them.</summary>
    private readonly HashSet<string> _together = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HistoryEntry> _others = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Starts the download and the checks.</summary>
    /// <param name="index">The card's row in the run.</param>
    /// <param name="firstVerified">Completed when the package passed every check.</param>
    /// <param name="copy">
    /// Instead of the download. The PC may
    /// have no internet then, so a signature also counts when nobody can say whether its certificate was revoked.
    /// </param>
    /// <param name="ct">Stops them; an install that has started finishes.</param>
    public GpuCardInstall(
        CardPlan card,
        HistoryFile history,
        int index,
        int count,
        TaskCompletionSource firstVerified,
        IProgress<UpdateEvent>? progress,
        CopyInstaller? copy,
        CancellationToken ct)
    {
        _copy = copy;
        _check = card.Check;
        _offer = _check.Offer!;
        _device = _check.Gpu.Device;
        _history = history;
        _options = card.Options;
        _progress = progress;
        (_index, _count) = (index, count);
        _run = SecureDirectory.CreateUnique("work");
        Ready = Task.Run(() => PrepareAsync(firstVerified, ct), CancellationToken.None);
    }

    public Task Ready { get; }

    public bool WillInstall => _refused is null;

    /// <summary>What an added card says when the package did not go in; null when it did or nothing was tried yet.</summary>
    public string? ProblemForOthers { get; private set; }

    /// <summary>
    /// Whether <paramref name="card"/> needs no install of its own next to this one: NVIDIA's setup puts the driver on every NVIDIA
    /// card at once, and Windows puts AMD's on every card of one model. A second run would download 1 GB and then find the card up
    /// to date.
    /// </summary>
    public bool IsAlsoFor(CardPlan card) => GpuChecker.GoesInWith(_check, card.Check);

    /// <summary>The card has a row of its own (<see cref="GpuCardTogether"/>). To be said before the installs start.</summary>
    public void AddTogether(Device card) => _together.Add(card.InstanceId);

    /// <summary>What the install did to a card that was added, or why the package does not go onto it; null when neither is known.</summary>
    public HistoryEntry? EntryOf(Device card, RestorePointHandle? point) =>
        _others.GetValueOrDefault(card.InstanceId)
        ?? (_keepsItsDriver is var (other, _) && string.Equals(other.InstanceId, card.InstanceId, StringComparison.OrdinalIgnoreCase) ? KeptEntry(point) : null);

    public HistoryEntry? OtherNotInstalled(RestorePointHandle? point) =>
        _keepsItsDriver is var (card, _) && !_together.Contains(card.InstanceId) ? KeptEntry(point) : null;

    /// <summary>WHY an entry for the other card too: the next check reads it and says so before the download (<see cref="GpuChecker.WithOtherCards"/>).</summary>
    private HistoryEntry? KeptEntry(RestorePointHandle? point) =>
        _keepsItsDriver is var (card, why) ? GpuUpdater.Entry(_history, card, _offer, InstallResult.KeptCurrent, why, point, null, null, null) : null;

    private async Task PrepareAsync(TaskCompletionSource firstVerified, CancellationToken ct)
    {
        try
        {
            _refused = await ProblemAsync(ct).ConfigureAwait(false);
            if (_refused is null)
            {
                // WHY only here: for AMD the unpacked package's INFs are checked too, and the log must not say "verified"
                // before a check that can still refuse the package.
                _progress?.Report(new PackageVerified(_index, Path.GetFileName(_pin!.Name), GpuUpdater.InstallerSigner(_offer.Vendor).CommonName));
                firstVerified.TrySetResult();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _refused = (InstallResult.Failed, Updater.CancelledReason);
        }
        catch (Exception ex)
        {
            // WHY every exception: like for the other drivers, a failed check ends in a history entry, not a crash.
            _refused = (InstallResult.Failed, ex switch
            {
                OperationCanceledException => "the download timed out",
                PackageVerificationException => $"the package was refused: {ex.Message}",
                _ => ex.Message,
            });
        }

        if (_refused is { } refused && !ct.IsCancellationRequested)
        {
            _progress?.Report(new NotGoingIn(_index, refused.Message));
        }
    }

    /// <summary>Downloads and checks the package. Null when it can go in, otherwise what the history says instead.</summary>
    private async Task<(InstallResult Result, string Message)?> ProblemAsync(CancellationToken ct)
    {
        // WHY asked here already: it takes a moment, the download 1 GB.
        if (StateProblem() is { } unfit)
        {
            return (InstallResult.Failed, unfit);
        }

        string installer = _copy is null ? await DownloadAsync(ct).ConfigureAwait(false) : await CopyAsync(_copy, ct).ConfigureAwait(false);
        _progress?.Report(new VerifyStarted(_index));
        _pin = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (GpuUpdater.InstallerProblem(installer, _offer, acceptRevocationOffline: _copy is not null) is { } problem)
        {
            return (InstallResult.Failed, problem);
        }

        IReadOnlyList<(string Name, DriverInf Inf)>? infs = null;
        if (_copy is not null && _offer.Vendor == GpuVendor.Nvidia)
        {
            var platform = TargetPlatform.FromSystemInfo(SystemInfoReader.Read()) ?? throw new PackageVerificationException("This system's architecture is not supported.");
            _progress?.Report(new GpuPackageExtracting(_device));
            infs = GpuUpdater.NvidiaInfs(_pin, _run.FullName, ct);
            if (NvidiaPackage.Mismatch(_device, infs, platform, _offer.Version) is { } mismatch)
            {
                return (InstallResult.Failed, mismatch);
            }
        }

        if (StateProblem() is { } changed)
        {
            return (InstallResult.Failed, changed);
        }

        if (_offer.Vendor == GpuVendor.Nvidia && GpuUpdater.DecidePcf(_pin, _device, _run.FullName, infs, _progress, ct) is { } decision)
        {
            _progress?.Report(new NvidiaPcfDecided(decision));
            _pcf = decision.Pass;
        }

        if (_offer.Vendor == GpuVendor.Amd)
        {
            _progress?.Report(new GpuPackageExtracting(_device));
            string packageDir = Directory.CreateDirectory(Path.Combine(_run.FullName, "package")).FullName;
            _amd = AmdDriverInstall.Prepare(_pin, packageDir, _check.Gpu with { Device = _device }, _offer, _check.PackageAlsoFor, _options, acceptRevocationOffline: _copy is not null, _progress, ct, out string? notAnUpdate, out var other);
            if (_amd is null && other is not null)
            {
                _cardProblem = AmdDriverInstall.OtherKeepsItsDriver;
                _keepsItsDriver = (other, $"{GpuUpdater.NotAnUpdatePrefix}{notAnUpdate}");
                return (InstallResult.Failed, _cardProblem);
            }

            if (_amd is null)
            {
                _cardProblem = notAnUpdate;

                // WHY KeptCurrent, not Failed: nothing went wrong, the card keeps a driver that ranks at least as high. The
                // check reads this entry and stops offering the release (GpuChecker.EarlierRefusal).
                return (InstallResult.KeptCurrent, $"{GpuUpdater.NotAnUpdatePrefix}{notAnUpdate}");
            }

            _device = _amd.Display.Device;
        }

        return null;
    }

    private async Task<string> DownloadAsync(CancellationToken ct)
    {
        _progress?.Report(new DownloadStarted(_index, _count, _device));
        using var downloader = GpuInstallerDownload.CreateDownloader(_offer.Vendor);
        var bytes = _progress is null ? null : new Updater.InlineProgress<DownloadProgress>(p => _progress.Report(new DownloadProgressed(_index, p)));
        var download = GpuInstallerDownload.For(_offer);
        string installer = await downloader.DownloadAsync(download, _run.FullName, ct, bytes).ConfigureAwait(false);
        _progress?.Report(new DownloadFinished(_index, download, new FileInfo(installer).Length));
        return installer;
    }

    private async Task<string> CopyAsync(CopyInstaller copy, CancellationToken ct)
    {
        _progress?.Report(new CopyStarted(_index, _count, _device));
        string installer = await copy(_run.FullName, OfflineDrivers.CopyReport(_index, _progress), ct).ConfigureAwait(false);
        _progress?.Report(new CopyFinished(_index, new FileInfo(installer).Length));
        return installer;
    }

    /// <summary>
    /// Why the package does not go onto the card as it is now, or null. WHY asked again right before the install too: the
    /// driver may have changed since (another tool, Windows Update).
    /// </summary>
    private string? StateProblem() => _cardProblem = FindStateProblem();

    private string? FindStateProblem()
    {
        var scan = DeviceScanner.Scan();
        if (GpuUpdater.Among(scan, _check.Gpu) is not { } now)
        {
            return "the graphics card is no longer present";
        }

        _device = now.Device;
        var state = GpuChecker.Evaluate(now, _check.Channel!.Value, _offer, _history.Current).State;
        return !GpuCheck.Offered(state) ? $"the package is no longer an update for the graphics card ({state})"
            : _offer.Vendor == GpuVendor.Nvidia ? NvidiaInstall.OtherCardProblem(_offer, _check.PackageAlsoFor, scan)
            : AmdDriverInstall.OtherCardProblem(_offer, _check.PackageAlsoFor, scan, GpuChecker.AmdReleaseOf);
    }

    public HistoryEntry NotInstalled(string reason, RestorePointHandle? point) =>
        GpuUpdater.Entry(_history, _device, _offer, _refused?.Result ?? InstallResult.Failed, _refused?.Message ?? reason, point, null, null, null);

    public async Task InstallAsync(RestorePointHandle? point, Action<HistoryEntry> record)
    {
        string? problem;
        try
        {
            problem = _refused?.Message ?? StateProblem();
            if (problem is null && _amd is not null)
            {
                _amd = AmdDriverInstall.Refresh(_amd, DeviceScanner.Scan(), _progress);
            }
        }
        catch (Exception ex) when (ex is Win32Exception or PackageVerificationException)
        {
            problem = ex.Message;
        }

        if (problem is not null)
        {
            ProblemForOthers = _cardProblem is null ? problem : $"the {(_offer.Vendor == GpuVendor.Nvidia ? "NVIDIA" : "AMD")} card it was to go in with could not be updated; check again";
            record(NotInstalled(problem, point));
            if (OtherNotInstalled(point) is { } kept)
            {
                record(kept);
            }

            return;
        }

        var entries = new List<HistoryEntry>();
        void Record(HistoryEntry entry)
        {
            entries.Add(entry);
            record(entry);
        }

        if (_amd is not null)
        {
            var twins = _amd.Display.Together.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
            AmdDriverInstall.Install(_amd, _offer, _history, point, CardCalls.Windows, GpuOptionCalls.Windows, _progress, e =>
            {
                if (e.Option is null && twins.Contains(e.DeviceInstanceId))
                {
                    RecordOther(e, Record);
                }
                else
                {
                    Record(e);
                }
            });
        }
        else
        {
            var ran = await RunInstallerAsync(point).ConfigureAwait(false);
            Record(ran.Card);
            foreach (var other in ran.Others)
            {
                RecordOther(other, record);
            }
        }

        // WHY only once the driver is in: without it the settings would be for the driver the user is leaving.
        if (entries[0].Result is not (InstallResult.Installed or InstallResult.RebootRequired))
        {
            ProblemForOthers = entries[0].Message;
        }
        else
        {
            // Removing the parts of an AMD package has said it already.
            if (_options.Count > 0 && _amd is not { LeftOut.Count: > 0 })
            {
                _progress?.Report(new GpuOptionsStarted());
            }

            GpuOptionRun.ApplySettings(
                _check.Gpu,
                _options,
                _offer.Name,
                entries.Any(e => e.Result == InstallResult.RebootRequired),
                _history,
                point,
                GpuOptionCalls.Windows,
                _progress,
                Record);
        }

        // The options of a card with a row of its own in this run come with that row (GpuCardTogether).
        foreach (var twin in (_amd?.Display.Together ?? []).Where(t => entries.Any(e => e.Option is null
            && e.Result is InstallResult.Installed or InstallResult.RebootRequired
            && string.Equals(e.DeviceInstanceId, t.InstanceId, StringComparison.OrdinalIgnoreCase))))
        {
            GpuOptionRun.ApplySettings(
                GpuDevices.From(twin)!, _options, _offer.Name, entries.Any(e => e.Result == InstallResult.RebootRequired), _history, point, GpuOptionCalls.Windows, _progress, Record);
        }

        // WHY last: it takes a minute, and its MSI writes the autostart entry of a part that was just left out.
        if (_amd?.InstallApp is { } app && entries[0].Result is InstallResult.Installed or InstallResult.RebootRequired)
        {
            GpuOptionRun.InstallApp(_device, _offer.Name, _history, point, GpuOptionCalls.Windows with { InstallApp = InstallerStillRunsException.Watch(app, () => _keepFolder = true) }, _progress, Record);
        }
    }

    /// <summary>Records what came of another card; one with a row of its own in this run gets the entry there.</summary>
    private void RecordOther(HistoryEntry entry, Action<HistoryEntry> record)
    {
        if (_together.Contains(entry.DeviceInstanceId))
        {
            _others[entry.DeviceInstanceId] = entry;
        }
        else
        {
            record(entry);
        }
    }

    /// <summary>Runs NVIDIA's setup, with a backup of every NVIDIA card first (<see cref="NvidiaInstall"/>).</summary>
    private async Task<NvidiaRun> RunInstallerAsync(RestorePointHandle? point)
    {
        var ran = await NvidiaInstall.RunAsync(
            _device,
            _offer,
            _history,
            point,
            () =>
            {
                string temp = Directory.CreateDirectory(Path.Combine(_run.FullName, "temp")).FullName;
                return InstallerProcess.RunAsync(_pin!.Name, GpuInstaller.Arguments(_offer.Vendor, _options, _pcf), temp, GpuUpdater.InstallTimeout);
            },
            CardCalls.Windows,
            _progress).ConfigureAwait(false);

        // WHY keep the folder: an installer that did not finish may still be using it.
        _keepFolder = ran.TimedOut;
        return ran;
    }

    /// <summary>Waits for a stopped download or check and deletes the work folder.</summary>
    public async ValueTask DisposeAsync()
    {
        await Ready.ConfigureAwait(false);
        if (_pin is not null)
        {
            await _pin.DisposeAsync().ConfigureAwait(false);
        }

        if (!_keepFolder)
        {
            Updater.DeleteWorkFolder(_run, _progress);
        }
    }
}
