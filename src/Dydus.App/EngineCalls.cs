using Dydus.Core.Background;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Sources.AppUpdate;
using Dydus.Sources.Download;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Sources.Oem;
using Dydus.Sources.WindowsUpdate;
using Dydus.Windows;

namespace Dydus.App;

/// <summary>
/// The engine calls behind the Drivers, Graphics card and History tabs. WHY in one place: a development build can
/// replace them with made-up results (the preview mode), to see screens that no single PC shows. A release build
/// always runs these defaults.
/// </summary>
internal sealed record EngineCalls
{
    internal delegate HistoryFile? HistoryOpener(out Exception? error);

    public static EngineCalls Current { get; private set; } = new();

    public Func<HardwareDump> TakeDump { get; init; } = UpdateChecker.TakeDump;

    /// <summary>The check; the action, when there is one, gets the results before Windows Update has answered.</summary>
    public Func<HardwareDump, TargetPlatform, InstallHistory?, Action<CheckRun>?, IProgress<CheckEvent>, Action<string>, CancellationToken, Task<CheckRun>> Check { get; init; } = UpdateChecker.CheckAsync;

    public Func<CheckRun, TargetPlatform, InstallHistory?, IProgress<CheckEvent>, Action<string>, CancellationToken, Task<CheckRun>> ContinueCheck { get; init; } = UpdateChecker.ContinueAsync;

    /// <summary>How long until the Microsoft Update Catalog can be asked again, after it asked to slow down.</summary>
    public Func<TimeSpan> CatalogWait { get; init; } = () => CatalogPace.Shared.RetryIn;

    public Func<AcerPack, HardwareDump, TargetPlatform, InstallHistory?, IProgress<AcerPackEvent>, Action<string>, CancellationToken, Task<AcerPackCheck>> CheckAcerPack { get; init; } = AcerPacks.CheckAsync;

    public Func<IReadOnlyList<DeviceUpdateCheck>, IReadOnlyList<CardPlan>, FollowUp, AcerPackCheck?, TargetPlatform, HistoryFile, UpdateOptions, IProgress<UpdateEvent>, Action<string>, CancellationToken, Task<UpdateOutcome>> Update { get; init; } =
        (plan, cards, followUp, pack, platform, history, options, progress, log, ct) => pack is null
            ? Updater.RunAsync(plan, cards, followUp, platform, history, options, progress, log, ct)
            : Updater.RunAsync(plan, pack, platform, history, options, progress, log, ct);

    /// <summary>Checks the graphics cards among the given devices, or of a new scan when null; also says whether this PC is a laptop.</summary>
    public Func<IReadOnlyList<Device>?, GpuChannels, InstallHistory?, Action<string>, CancellationToken, Task<(IReadOnlyList<GpuCheck> Checks, bool Laptop)>> CheckGraphics { get; init; } =
        async (devices, channels, history, log, ct) =>
        {
            var found = await GpuChecker.CheckAsync(devices ?? DeviceScanner.Scan(), channels, history, log, ct).ConfigureAwait(false);
            return (found, found.Count > 0 && PowerInfo.IsLaptop());
        };

    public Func<CardPlan, HistoryFile, UpdateOptions, IProgress<UpdateEvent>, CancellationToken, Task<UpdateOutcome>> UpdateGraphics { get; init; } = GpuUpdater.RunAsync;

    public Func<IReadOnlyList<Device>> Scan { get; init; } = DeviceScanner.Scan;

    public Func<InstallHistory, string, (RollbackPlan? Plan, RollbackProblem? Problem)> PrepareRollback { get; init; } =
        (history, id) => (Rollback.Prepare(history, id, out var problem), problem);

    public Func<RollbackPlan, HistoryFile, RollbackOutcome> RollBack { get; init; } = Rollback.Run;

    /// <summary>What Windows has now for each option of a card, whoever changed it: the ticks show this.</summary>
    public Func<GpuDevice, InstallHistory, IReadOnlyList<GpuOptionStatus>> ReadOptionStates { get; init; } = GpuOptionStates.Read;

    /// <summary>Whether the logged-on user has an app of the Microsoft Store; null when that can't be found out.</summary>
    public Func<StoreApp, bool?> HasStoreApp { get; init; } = StoreApps.IsInstalled;

    /// <summary>What "Apply" has to change so that a card is as its ticks say.</summary>
    public Func<GpuDevice, IReadOnlyList<GpuOption>, InstallHistory, IReadOnlyList<GpuOptionChange>> FindOptionChanges { get; init; } = GpuOptionRun.Changes;

    /// <summary>AMD's package for the parts among the changes that nothing on the PC can bring back; null when none needs it.</summary>
    public Func<GpuDevice, IReadOnlyList<GpuOptionChange>, InstallHistory, CancellationToken, Task<AmdPartOffer?>> FindPartOffer { get; init; } = AmdPartDownload.FindAsync;

    /// <summary>Changes advanced options of a graphics card without a driver install.</summary>
    public Func<GpuDevice, IReadOnlyList<GpuOptionChange>, GpuDriverOffer?, HistoryFile, UpdateOptions, IProgress<UpdateEvent>, CancellationToken, Task<UpdateOutcome>> ApplyOptions { get; init; } = GpuOptionRun.RunAsync;

    /// <summary>Undoes an advanced option of a graphics card.</summary>
    public Func<HistoryFile, HistoryEntry, RollbackOutcome> UndoOption { get; init; } = GpuOptionRun.Undo;

    public HistoryOpener OpenHistory { get; init; } = HistoryFile.TryOpen;

    /// <summary>Whether the copy an entry names is still there (<see cref="OldBackups"/> deletes the ones no rollback can use).</summary>
    public Func<string, bool> HasBackup { get; init; } = DriverBackup.Exists;

    public Func<IDisposable?> TakeRunLock { get; init; } = RunLock.TryTake;

    public Func<BackgroundStatus?> ReadBackground { get; init; } = BackgroundSchedule.Read;

    public Action<CheckFrequency, Func<AppSettings>> TurnOnBackground { get; init; } = BackgroundSchedule.TurnOn;

    /// <summary>False when the notifier's registration may still be there.</summary>
    public Func<bool> TurnOffBackground { get; init; } = () => BackgroundSchedule.TurnOff();

    public Func<bool> StartBackgroundCheck { get; init; } = BackgroundSchedule.CheckNow;

    /// <summary>Writes the settings copy the notifier reads, when the background check is on.</summary>
    public Func<Func<AppSettings>, bool> SyncBackground { get; init; } = BackgroundSchedule.SyncSettings;

    public Func<NotificationState> ReadNotifications { get; init; } = NotificationFile.Read;

    public Action<Func<NotificationState, NotificationState>> ChangeNotifications { get; init; } =
        change => NotificationFile.Update(change, resetUnreadable: false);

    /// <inheritdoc cref="WindowsUpdatePolicy.KeepsDriversOut"/>
    public Func<bool?> KeepsDriversOut { get; init; } = WindowsUpdatePolicy.KeepsDriversOut;

    /// <inheritdoc cref="WindowsUpdatePolicy.IsSupported"/>
    public Func<bool> CanKeepDriversOut { get; init; } = WindowsUpdatePolicy.IsSupported;

    /// <inheritdoc cref="WindowsUpdatePolicy.KeepDriversOut"/>
    public Func<bool, string?> KeepDriversOut { get; init; } = WindowsUpdatePolicy.KeepDriversOut;

    /// <inheritdoc cref="WindowsUpdateSource.SetHiddenAsync"/>
    public Func<IReadOnlyList<string>, bool, Task<IReadOnlyList<string>>> HideInWindowsUpdate { get; init; } =
        (updateIds, hidden) => WindowsUpdateSource.SetHiddenAsync(updateIds, hidden, CancellationToken.None);

    /// <summary>Restarts Windows, after which the app opens once by itself; an error text when Windows refused.</summary>
    public Func<string?> Restart { get; init; } = () =>
    {
        AfterRestart.Prepare(Environment.ProcessPath!);
        string? error = SystemRestart.Restart();
        if (error is not null)
        {
            AfterRestart.Cancel();
        }

        return error;
    };

    /// <summary>
    /// Shuts the PC down; an error text when Windows refused. WHY the app does not open by itself after it, as after a restart: the
    /// next start can be days later, and then nobody waits for it.
    /// </summary>
    public Func<string?> ShutDown { get; init; } = SystemRestart.ShutDown;

    /// <inheritdoc cref="AfterRestart.Remember"/>
    public Func<IReadOnlyCollection<string>?, bool, bool, bool> RememberForRestart { get; init; } = AfterRestart.Remember;

    /// <summary>What was done before Windows was restarted; null when there is nothing to say.</summary>
    public Func<RestartSummary?> TakeRestart { get; init; } = AfterRestart.Take;

    /// <summary>How many driver packages Windows does not need any more, and their size.</summary>
    public Func<(int Count, long Bytes)> FindOldPackages { get; init; } = () =>
    {
        // WHY not the ones of devices that are not connected: those may come back and need them.
        var old = StoreCleaner.Find().Candidates.Where(c => c.Reason == CleanupReason.OlderVersion).ToList();
        return (old.Count, StoreCleanup.TotalSize(old));
    };

    /// <summary>The latest release of DYDUŚ on GitHub; null when none has been published yet.</summary>
    public Func<CancellationToken, Task<AppRelease?>> LatestRelease { get; init; } = AppInstall.LatestAsync;

    /// <summary>Downloads the installer of a newer DYDUŚ and returns its path.</summary>
    public Func<AppRelease, IProgress<DownloadProgress>, Action<string>, Task<string>> DownloadUpdate { get; init; } =
        (release, progress, log) => AppInstall.DownloadUpdateAsync(release, progress, log, CancellationToken.None);

    public Action<string> StartInstaller { get; init; } = AppInstall.Start;

#if DEBUG
    public static void Replace(EngineCalls calls) => Current = calls;
#endif
}
