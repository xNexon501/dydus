using System.ComponentModel;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Sources.Download;
using Dydus.Sources.Gpu;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>
/// One NVIDIA or AMD graphics card of a run: downloads the maker's installer into an admin-only work folder and checks its
/// signature and version in the background, then, when it is the card's turn, backs up the current drivers and installs the
/// display driver and the card's HDMI audio driver only. NVIDIA: the installer runs silently with just those two
/// components. AMD: the installer is not run; its driver INFs are unpacked and installed the PnP way
/// (<see cref="AmdDriverInstall"/>). The advanced options the user chose come last (<see cref="GpuOptionRun"/>).
/// </summary>
internal sealed class GpuCardInstall : ICardInstall, IAsyncDisposable
{
    private readonly GpuCheck _check;
    private readonly GpuDriverOffer _offer;
    private readonly HistoryFile _history;
    private readonly IReadOnlyList<GpuOption> _options;
    private readonly IProgress<UpdateEvent>? _progress;
    private readonly DirectoryInfo _run;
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
    private bool _keepFolder;

    /// <summary>The refusal is about this card as it is now, not about the package.</summary>
    private string? _cardProblem;

    /// <summary>The other cards of the run that this install is for too, and what came of it for them.</summary>
    private readonly HashSet<string> _together = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HistoryEntry> _others = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Starts the download and the checks.</summary>
    /// <param name="index">The card's row in the run.</param>
    /// <param name="firstVerified">Completed when the package passed every check.</param>
    /// <param name="ct">Stops them; an install that has started finishes.</param>
    public GpuCardInstall(CardPlan card, HistoryFile history, int index, int count, TaskCompletionSource firstVerified, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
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
    /// Whether <paramref name="card"/> needs no install of its own next to this one. WHY only NVIDIA: its setup puts the driver
    /// on every NVIDIA card at once, so a second run would download 1 GB and then find the card up to date.
    /// </summary>
    /// <remarks>WHY the file and not the version: GeForce and professional cards get different packages of one version.</remarks>
    public bool IsAlsoFor(CardPlan card) => _offer.Vendor == GpuVendor.Nvidia && card.Check.Offer is { Vendor: GpuVendor.Nvidia } offer && offer.DownloadUrl == _offer.DownloadUrl;

    /// <summary>The card has a row of its own (<see cref="GpuCardTogether"/>). To be said before the installs start.</summary>
    public void AddTogether(Device card) => _together.Add(card.InstanceId);

    /// <summary>What the setup did to a card that was added; null when it did not change it.</summary>
    public HistoryEntry? EntryOf(Device card) => _others.GetValueOrDefault(card.InstanceId);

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

        _progress?.Report(new DownloadStarted(_index, _count, _device));
        string installer;
        using (var downloader = GpuInstallerDownload.CreateDownloader(_offer.Vendor))
        {
            var bytes = _progress is null ? null : new Updater.InlineProgress<DownloadProgress>(p => _progress.Report(new DownloadProgressed(_index, p)));
            var download = GpuInstallerDownload.For(_offer);
            installer = await downloader.DownloadAsync(download, _run.FullName, ct, bytes).ConfigureAwait(false);
            _progress?.Report(new DownloadFinished(_index, download, new FileInfo(installer).Length));
        }

        _progress?.Report(new VerifyStarted(_index));
        _pin = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (GpuUpdater.InstallerProblem(installer, _offer) is { } problem)
        {
            return (InstallResult.Failed, problem);
        }

        if (StateProblem() is { } changed)
        {
            return (InstallResult.Failed, changed);
        }

        if (_offer.Vendor == GpuVendor.Nvidia && GpuUpdater.DecidePcf(_pin, _device, _run.FullName, _progress, ct) is { } decision)
        {
            _progress?.Report(new NvidiaPcfDecided(decision));
            _pcf = decision.Pass;
        }

        if (_offer.Vendor == GpuVendor.Amd)
        {
            _progress?.Report(new GpuPackageExtracting(_device));
            string packageDir = Directory.CreateDirectory(Path.Combine(_run.FullName, "package")).FullName;
            _amd = AmdDriverInstall.Prepare(_pin, packageDir, _check.Gpu with { Device = _device }, _offer, _options, _progress, ct, out string? notAnUpdate);
            if (_amd is null)
            {
                // WHY KeptCurrent, not Failed: nothing went wrong, the card keeps a driver that ranks at least as high. The
                // check reads this entry and stops offering the release (GpuChecker.EarlierRefusal).
                return (InstallResult.KeptCurrent, $"{GpuUpdater.NotAnUpdatePrefix}{notAnUpdate}");
            }

            _device = _amd.Display.Device;
        }

        return null;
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
            : null;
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
            ProblemForOthers = _cardProblem is null ? problem : "the NVIDIA card it was to go in with could not be updated; check again";
            record(NotInstalled(problem, point));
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
            AmdDriverInstall.Install(_amd, _offer, _history, point, _progress, Record);
        }
        else
        {
            var ran = await RunInstallerAsync(point).ConfigureAwait(false);
            Record(ran.Card);
            foreach (var other in ran.Others)
            {
                // A card with a row of its own in this run gets the entry there.
                if (_together.Contains(other.DeviceInstanceId))
                {
                    _others[other.DeviceInstanceId] = other;
                }
                else
                {
                    record(other);
                }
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
