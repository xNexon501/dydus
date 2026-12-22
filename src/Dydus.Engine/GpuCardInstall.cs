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
    private string? StateProblem()
    {
        if (GpuUpdater.Fresh(_check.Gpu) is not { } now)
        {
            return "the graphics card is no longer present";
        }

        _device = now.Device;
        var state = GpuChecker.Evaluate(now, _check.Channel!.Value, _offer, _history.Current).State;
        return GpuCheck.Offered(state) ? null : $"the package is no longer an update for the graphics card ({state})";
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
            Record(await RunInstallerAsync(point).ConfigureAwait(false));
        }

        // WHY only once the driver is in: without it the settings would be for the driver the user is leaving.
        if (entries[0].Result is InstallResult.Installed or InstallResult.RebootRequired)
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

    /// <summary>Backs up the card's driver and runs the maker's installer.</summary>
    private async Task<HistoryEntry> RunInstallerAsync(RestorePointHandle? point)
    {
        string entryId = _history.Current.NewId(DateTimeOffset.Now);
        string? backup = null;
        HistoryEntry Entry(InstallResult result, string? message, Device? after = null) => GpuUpdater.Entry(_history, _device, _offer, result, message, point, backup, entryId, after);

        // WHY before the backup: copying the old driver takes seconds too, and from here on this card is what the run works on.
        _progress?.Report(new GpuInstallStarted(_device, _offer.Version));
        try
        {
            backup = DriverBackup.Backup(_device, entryId);

            // WHY "restart needed" in the note: that entry names no version, and Windows' number of the new driver is not known
            // before it is in.
            _history.BeginInstall(Entry(InstallResult.RebootRequired, null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            backup = null;
            return Entry(InstallResult.Failed, $"backup failed, not installed: {ex.Message}");
        }

        InstallerRun ran;
        try
        {
            string temp = Directory.CreateDirectory(Path.Combine(_run.FullName, "temp")).FullName;
            ran = await InstallerProcess.RunAsync(_pin!.Name, GpuInstaller.Arguments(_offer.Vendor, _options, _pcf), temp, GpuUpdater.InstallTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // WHY every exception, with the backup in the entry: the installer may have started (or been blocked by security
            // software); either way the run must end in a history entry that keeps the way back.
            return Entry(InstallResult.Failed, $"the installer could not be run: {ex.Message}");
        }

        // WHY keep the folder: an installer that did not finish may still be using it.
        _keepFolder = ran.TimedOut;
        Device? after;
        try
        {
            after = GpuUpdater.Fresh(_check.Gpu)?.Device;
        }
        catch (Win32Exception ex)
        {
            return Entry(InstallResult.Failed, $"the graphics card could not be checked after the install: {ex.Message}");
        }

        if (ran.TimedOut)
        {
            return Entry(InstallResult.Failed, GpuUpdater.TimedOutReason, after);
        }

        var decided = GpuInstaller.Decide(
            GpuInstaller.Interpret(_offer.Vendor, ran.ExitCode!.Value),
            DriverVersion.ParseOrNull(_device.Driver?.Version),
            DriverVersion.ParseOrNull(after?.Driver?.Version),
            after is not null && DeviceRestart.Needed(after));
        var result = decided.Status switch
        {
            GpuInstallStatus.Installed => InstallResult.Installed,
            GpuInstallStatus.RebootRequired => InstallResult.RebootRequired,
            _ => InstallResult.Failed,
        };
        string? message = decided.Message;
        if (result == InstallResult.RebootRequired)
        {
            message ??= Updater.RestartReason;
        }
        else if (result == InstallResult.Installed && GpuUpdater.ProblemAfterInstall(_device, after) is { } problem)
        {
            message = message is null ? problem : $"{message}; {problem}";
        }

        return Entry(result, message, after);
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
