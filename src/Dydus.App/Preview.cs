#if DEBUG
using System.Globalization;
using Dydus.Core;
using Dydus.Core.Background;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Sources;
using Dydus.Sources.AppUpdate;
using Dydus.Sources.Download;
using Dydus.Sources.Oem;
using Dydus.Sources.WindowsUpdate;
using Dydus.Windows;

namespace Dydus.App;

/// <summary>
/// Shows the app with made-up results, for screens that no single PC has (missing drivers, every notice at once, failed
/// installs). Development builds only: a release build compiles none of this.
/// <c>Dydus.exe --preview new-pc|laptop|asus|intel|up-to-date|nothing-new|offline|cards|twins|twins-refused|nvidia-twins|nvidia-mixed [--lang pl|en|ru] [--theme light|dark] [--fast] [--restore-off] [--restarted] [--continue] [--new-version] [--updated] [--not-updated] [--download-fails] [--late <seconds after the other sources that Windows Update answers>]</c>.
/// WHY refused with admin rights: on the Tools tab only the list of devices is made up, and without admin rights Windows
/// itself refuses to change a device or a driver. What needs no admin rights (the background check's task and its files in the user's
/// profile) is made up too, or the preview would change the real ones. Start it with the environment variable <c>__COMPAT_LAYER=RunAsInvoker</c>.
/// </summary>
internal static partial class Preview
{
    private static Pc _pc = null!;
    private static double _pace = 1;
    private static bool _restoreOff;
    private static double? _late;
    private static string _folder = "";

    /// <summary>Drivers the preview "installed" or rolled back, by device: the next scan finds these.</summary>
    private static readonly Dictionary<string, InstalledDriver> _changed = new(StringComparer.OrdinalIgnoreCase);

    public static bool On { get; private set; }

    /// <summary>Null leaves the theme to Windows.</summary>
    public static Microsoft.UI.Xaml.ElementTheme? Theme { get; private set; }

    /// <summary>Turns the preview on when the arguments ask for it. False: they do, but it can't start.</summary>
    public static bool TryStart(string[] args)
    {
        if (args is not ["--preview", var name, .. var rest])
        {
            return true;
        }

        if (Elevation.IsElevated() || Pcs(name) is not { } pc)
        {
            return false;
        }

        string? Value(string option) => Array.IndexOf(rest, option) is >= 0 and var i && i + 1 < rest.Length ? rest[i + 1] : null;
        _pc = pc;
        _pace = rest.Contains("--fast") ? 0.1 : 1;
        _restoreOff = rest.Contains("--restore-off");
        _late = double.TryParse(Value("--late"), CultureInfo.InvariantCulture, out double late) ? late : null;
        Theme = Value("--theme") switch
        {
            "light" => Microsoft.UI.Xaml.ElementTheme.Light,
            "dark" => Microsoft.UI.Xaml.ElementTheme.Dark,
            _ => null,
        };
        _folder = Directory.CreateTempSubdirectory("dydus-preview-").FullName;
        AppLogs.PreviewFolder = Directory.CreateDirectory(Path.Combine(_folder, "logs")).FullName;
        new InstallHistory(InstallHistory.CurrentSchemaVersion, pc.History).Save(HistoryPath);
        AppConfig.UseInMemory(AppSettings.Default with
        {
            Language = Value("--lang") switch { "pl" => UiLanguage.Polish, "ru" => UiLanguage.Russian, "en" => UiLanguage.English, _ => UiLanguage.Windows },
            Ignored = pc.Ignored,
            UpdatingTo = rest.Contains("--updated") ? BackgroundCheck.RunningVersion.ToString() : rest.Contains("--not-updated") ? NextVersion.ToString() : null,
        });
        EngineCalls.Replace(new EngineCalls
        {
            TakeDump = TakeDump,
            Check = CheckAsync,
            ContinueCheck = ContinueAsync,
            CatalogWait = CatalogWait,
            CheckAcerPack = CheckAcerPackAsync,
            Update = UpdateAsync,
            CheckGraphics = CheckGraphicsAsync,
            UpdateGraphics = UpdateGraphicsAsync,
            Scan = Devices,
            PrepareRollback = PrepareRollback,
            RollBack = RollBack,
            UndoOption = UndoOption,
            FindOptionChanges = FindOptionChanges,
            ReadOptionStates = ReadOptionStates,
            HasStoreApp = _ => name == "cards",
            FindPartOffer = FindPartOfferAsync,
            ApplyOptions = ApplyOptionsAsync,
            OpenHistory = OpenHistory,
            HasBackup = _ => true,
            TakeRunLock = TakeRunLock,
            ReadBackground = () => _background,
            TurnOnBackground = TurnOnBackground,
            TurnOffBackground = () =>
            {
                _background = null;
                return true;
            },
            StartBackgroundCheck = StartBackgroundCheck,
            SyncBackground = _ => _background is not null,
            ReadNotifications = () => _notifications,
            ChangeNotifications = change => _notifications = change(_notifications),
            KeepsDriversOut = () => _driversKeptOut,
            CanKeepDriversOut = () => name != "new-pc",
            KeepDriversOut = keepOut =>
            {
                _driversKeptOut = keepOut;
                return null;
            },
            HideInWindowsUpdate = async (updateIds, _) =>
            {
                await Wait(1, CancellationToken.None);
                return updateIds;
            },
            Restart = () => "this is a preview, Windows is not restarted",
            ShutDown = () => "this is a preview, the PC stays on",
            TakeRestart = () => rest.Contains("--restarted") || rest.Contains("--continue") ? Restarted(rest.Contains("--continue")) : null,
            RememberForRestart = (leftOut, _, _) => leftOut is not null,
            FindOldPackages = () => (12, 1_430_000_000),
            LatestRelease = ct => LatestReleaseAsync(rest.Contains("--new-version"), ct),
            DownloadUpdate = (release, progress, _) => DownloadUpdateAsync(progress, rest.Contains("--download-fails")),
            StartInstaller = _ => { },
        });
        On = true;
        return true;
    }

    private static string HistoryPath => Path.Combine(_folder, "history.json");

    private static Task Wait(double seconds, CancellationToken ct) => Task.Delay(TimeSpan.FromSeconds(seconds * _pace), ct);

    private static void Pause(double seconds) => Thread.Sleep(TimeSpan.FromSeconds(seconds * _pace));

    private static AppVersion NextVersion => BackgroundCheck.RunningVersion with { Patch = BackgroundCheck.RunningVersion.Patch + 1 };

    private static async Task<AppRelease?> LatestReleaseAsync(bool newer, CancellationToken ct)
    {
        await Wait(1, ct);
        var version = newer ? NextVersion : BackgroundCheck.RunningVersion;
        return new AppRelease(version, $"v{version}", new Uri("https://github.com/xNexon501/dydus/releases"), DateTimeOffset.Now);
    }

    private static async Task<string> DownloadUpdateAsync(IProgress<DownloadProgress> progress, bool fails)
    {
        const long Total = 90_000_000;
        for (int i = 0; i <= 20; i++)
        {
            progress.Report(new DownloadProgress(Total * i / 20, Total));
            if (fails && i == 10)
            {
                throw new IOException("the connection was closed (preview).");
            }

            await Wait(0.5, CancellationToken.None);
        }

        return "";
    }

    private static HistoryFile? OpenHistory(out Exception? error)
    {
        error = null;
        return HistoryFile.OpenUnchecked(HistoryPath);
    }

    private static RestartSummary Restarted(bool goOn)
    {
        var history = HistoryFile.OpenUnchecked(HistoryPath);
        var rows = _pc.Rows.Where(r => r.Newer is not null).Take(6).ToList();
        List<HistoryEntry> entries = [.. rows.Select((r, i) => EntryFor(history, r.Device, r.Newer!, r.Device.HardwareIds[0], i == 4 ? InstallResult.Failed : InstallResult.RebootRequired, null))];
        _changed.Clear();
        return new RestartSummary(entries, new RestartNote("before", goOn, [], WithoutRestorePoint: false));
    }

    private static bool _driversKeptOut;
    private static BackgroundStatus? _background;
    private static NotificationState _notifications = NotificationState.Default;

    private static void TurnOnBackground(CheckFrequency frequency, Func<AppSettings> settings)
    {
        Pause(1);
        _background = new BackgroundStatus(
            BackgroundTaskKind.Check, frequency, DateTime.Now.AddDays(1), null, LastCheckResult.NeverRun, 0, Running: false, Enabled: true, BackgroundSchedule.NotifierPath, null);
    }

    /// <summary>"Check now": runs for a moment and finds two drivers.</summary>
    private static bool StartBackgroundCheck()
    {
        if (_background is not { Running: false } idle)
        {
            return false;
        }

        _background = idle with { Running = true };
        Task.Run(async () =>
        {
            await Wait(8, CancellationToken.None);
            var found = Enumerable.Range(1, _pc.Offline ? 0 : 2).Select(i => new FoundUpdate(FoundKind.Driver, $"PREVIEW\\{i}", $"Device {i}", "1.0"));
            _notifications = _notifications with { Found = [.. found], Offline = _pc.Offline };
            _background = idle with { Running = false, LastRun = DateTime.Now, LastResult = LastCheckResult.Ok };
        });
        return true;
    }

    private static FileStream? TakeRunLock()
    {
        try
        {
            return new FileStream(Path.Combine(_folder, "update.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static Device Now(Device device) => !_changed.TryGetValue(device.InstanceId, out var driver) ? device : device with
    {
        // Windows takes a graphics card's name from its driver.
        FriendlyName = device.FriendlyName == "Microsoft Basic Display Adapter" && driver.Provider != "Microsoft" ? "NVIDIA GeForce RTX 4070" : device.FriendlyName,
        Driver = driver,
        ProblemCode = null,
    };

    private static HardwareDump TakeDump()
    {
        Pause(2);
        return new HardwareDump
        {
            CreatedUtc = DateTimeOffset.UtcNow,
            ToolVersion = ProductInfo.Version,
            System = _pc.System,
            Devices = Devices(),
        };
    }

    private static IReadOnlyList<Device> Devices() =>
        [.. _pc.Rows.Select(r => Now(r.Device)), .. _pc.Cards.Select(c => Now(c.Device)), .. _pc.CardParts];

    private static DeviceResult ResultOf(Row row, bool catalogDone)
    {
        var device = Now(row.Device);
        bool pending = row.Pending && !catalogDone;
        if (row.Error is { } error)
        {
            return new DeviceResult(device, null, error, false);
        }

        bool offered = row.Newer is { } newer && !pending && device.Driver?.Version != newer.Version.ToString();
        var status = offered ? UpdateStatus.UpdateAvailable : row.Current || (row.Newer is not null && !pending) ? UpdateStatus.UpToDate : UpdateStatus.NotFound;
        var best = offered ? new DriverOffer(row.Newer!, row.SharedId ?? device.HardwareIds[0], 0) : null;
        return new DeviceResult(device, new DeviceUpdateCheck(device, status, best, row.Storage, []), null, pending);
    }

    private static async Task<CheckRun> CheckAsync(
        HardwareDump dump, TargetPlatform platform, InstallHistory? history, Action<CheckRun>? early, IProgress<CheckEvent> progress, Action<string> log, CancellationToken ct)
    {
        progress.Report(new WindowsUpdateStarted(_pc.Rows.Count));
        var others = Task.WhenAll(CheckCatalogAsync(progress, log, ct), CheckMakerAsync(progress, ct));
        if (_late is { } late)
        {
            await others.ConfigureAwait(false);
            if (!_pc.Offline)
            {
                early?.Invoke(RunOf(dump, windowsUpdate: false));
            }

            await Task.Delay(TimeSpan.FromSeconds(late), ct).ConfigureAwait(false);
        }
        else
        {
            await Wait(_pc.Offline ? 3 : 12, ct).ConfigureAwait(false);
        }

        progress.Report(_pc.WindowsUpdateError is { } error
            ? new WindowsUpdateFailed(error, SourceProblem.NoAnswer)
            : new WindowsUpdateFinished(_pc.Rows.Count(IsWindowsUpdates)));
        await others.ConfigureAwait(false);
        return RunOf(dump, windowsUpdate: true);
    }

    private static bool IsWindowsUpdates(Row row) => row.Newer?.Source == DriverCandidate.WindowsUpdateSourceName;

    private static async Task CheckMakerAsync(IProgress<CheckEvent> progress, CancellationToken ct)
    {
        if (_pc.Maker is { } maker)
        {
            progress.Report(new OemCatalogStarted(maker));
            await Wait(3, ct).ConfigureAwait(false);
            progress.Report(new OemCatalogFinished(maker, _pc.AcerPack?.Model ?? _pc.System.SystemProductName));
        }
    }

    /// <param name="windowsUpdate">With what Windows Update has; without it a device has what another source had for it, or nothing.</param>
    private static CheckRun RunOf(HardwareDump dump, bool windowsUpdate)
    {
        var rows = _pc.Rows.Select(r => windowsUpdate || !IsWindowsUpdates(r) ? r : r with { Newer = r.Others });
        bool failed = windowsUpdate && _pc.WindowsUpdateError is not null;
        return new CheckRun([.. rows.Select(r => ResultOf(r, catalogDone: false))], failed ? [$"Windows Update failed: {_pc.WindowsUpdateError}"] : [], failed, GpuDevices.Find(dump.Devices), _pc.CardParts)
        {
            AcerPack = _pc.AcerPack,
            Offline = _pc.Offline,
            Failures = [.. _pc.Failures.Where(f => windowsUpdate || f.Source != DriverCandidate.WindowsUpdateSourceName)],
            InternetWorks = !_pc.Offline,
            WindowsUpdateDrivers = !windowsUpdate || failed ? new Dictionary<string, IReadOnlyList<WindowsUpdateDriver>>()
                : _pc.Rows.Where(IsWindowsUpdates).Select(r => (r.Device, r.Newer!.Title))
                    .Concat(_pc.Cards.Select(c => (c.Device, Title: "NVIDIA - Display - 32.0.15.9186")))
                    .ToDictionary(r => r.Device.InstanceId, r => (IReadOnlyList<WindowsUpdateDriver>)[new($"preview {r.Device.InstanceId}", r.Title, IsHidden: false)]),
            RealtekLanNotes = _pc.Realtek is { } release
                ? [.. dump.Devices.Where(RealtekLan.IsRealtekLan).Select(d => new RealtekLanNote(d, d.Driver!.Version!, release))]
                : [],
        };
    }

    /// <summary>The catalog's part of a check, next to the other sources as in a real one.</summary>
    private static async Task CheckCatalogAsync(IProgress<CheckEvent> progress, Action<string> log, CancellationToken ct)
    {
        progress.Report(new CatalogStarted(_pc.Rows.Count));
        var queue = _pc.Rows.Where(r => !r.Pending).ToList();
        for (int i = 0; i < queue.Count; i++)
        {
            log($"GET https://www.catalog.update.microsoft.com/Search.aspx?q={queue[i].Device.HardwareIds[0]}");
            await Wait((_pc.Offline ? 3.0 : 14.0) / queue.Count, ct).ConfigureAwait(false);
            progress.Report(new CatalogProgressed(i + 1, _pc.Rows.Count, queue[i].Device.DisplayName));
        }

        progress.Report(new CatalogFinished(queue.Count, _pc.Rows.Count - queue.Count));
    }

    private static long _catalogFreeAt;

    /// <summary>Counts down one minute after the first question (a real wait is up to 5), then the catalog is free.</summary>
    private static TimeSpan CatalogWait()
    {
        if (_catalogFreeAt == 0)
        {
            _catalogFreeAt = Environment.TickCount64 + (long)(60_000 * _pace);
        }

        return TimeSpan.FromMilliseconds(Math.Max(0, _catalogFreeAt - Environment.TickCount64));
    }

    private static async Task<CheckRun> ContinueAsync(CheckRun previous, TargetPlatform platform, InstallHistory? history, IProgress<CheckEvent> progress, Action<string> log, CancellationToken ct)
    {
        int pending = previous.Results.Count(r => r.CatalogPending);
        for (int i = 0; i < pending; i++)
        {
            await Wait(1.2, ct).ConfigureAwait(false);
            progress.Report(new CatalogProgressed(i + 1, pending, ""));
        }

        return previous with { Results = [.. _pc.Rows.Select(r => ResultOf(r, catalogDone: true))] };
    }

    private static async Task<AcerPackCheck> CheckAcerPackAsync(
        AcerPack pack, HardwareDump dump, TargetPlatform platform, InstallHistory? history, IProgress<AcerPackEvent> progress, Action<string> log, CancellationToken ct)
    {
        await DownloadAsync(1900, 12, p => progress.Report(new AcerPackDownloadProgressed(p)), ct).ConfigureAwait(false);
        progress.Report(new AcerPackReading());
        await Wait(4, ct).ConfigureAwait(false);
        progress.Report(new AcerPackUnpacking());
        await Wait(3, ct).ConfigureAwait(false);
        var run = new CheckRun([.. _pc.Rows.Select(r => ResultOf(r with { Pending = false, Error = null }, catalogDone: true))], [], false, GpuDevices.Find(dump.Devices), _pc.CardParts) { AcerPack = pack };
        var work = Directory.CreateDirectory(Path.Combine(_folder, "acer"));
        return new AcerPackCheck(pack, run, work, work.FullName, [], [], new Dictionary<string, string>());
    }

    private static async Task DownloadAsync(long megabytes, double seconds, Action<DownloadProgress> report, CancellationToken ct)
    {
        const int Steps = 40;
        long total = megabytes << 20;
        for (int i = 1; i <= Steps; i++)
        {
            await Wait(seconds / Steps, ct).ConfigureAwait(false);
            report(new DownloadProgress(total * i / Steps, total));
        }
    }

    /// <summary>The restore point part of a run. False when the user cancelled in the question.</summary>
    private static async Task<bool> MakeRestorePointAsync(UpdateOptions options, IProgress<UpdateEvent> progress, CancellationToken ct)
    {
        progress.Report(new RestorePointStarted());
        if (_restoreOff)
        {
            await Wait(2, ct).ConfigureAwait(false);
            progress.Report(new RestorePointOff(false));
            progress.Report(new RestorePointAsked());
            switch (await options.AskWhenRestoreOff!(false, ct).ConfigureAwait(false))
            {
                case RestorePointChoice.Cancel:
                    return false;
                case RestorePointChoice.ContinueWithout:
                    progress.Report(new RestorePointSkipped());
                    return true;
                default:
                    _restoreOff = false;
                    progress.Report(new RestorePointTurningOn());
                    break;
            }
        }

        await Wait(8, ct).ConfigureAwait(false);
        progress.Report(new RestorePointReady(new RestorePointHandle(42, true)));
        return true;
    }

    private static async Task<UpdateOutcome> UpdateAsync(
        IReadOnlyList<DeviceUpdateCheck> plan, IReadOnlyList<CardPlan> cards, FollowUp followUp, AcerPackCheck? pack, TargetPlatform platform, HistoryFile history, UpdateOptions options,
        IProgress<UpdateEvent> progress, Action<string> log, CancellationToken ct)
    {
        var entries = new SortedDictionary<int, HistoryEntry>();
        int count = plan.Count + cards.Count;
        int next = count;

        void Add(int index, HistoryEntry entry)
        {
            history.Add(entry);
            entries[index] = entry;
            progress.Report(new EntryRecorded(index, entry));
        }

        void Record(int index, InstallResult result, string? message)
        {
            if (index < plan.Count)
            {
                Add(index, EntryFor(history, plan[index].Device, plan[index].Best!.Candidate, plan[index].Best!.MatchedId, result, message));
                return;
            }

            var card = cards[index - plan.Count];
            var entry = CardEntry(history, card.Check, result, message);
            Add(index, entry);
            if (card.Options.Count > 0)
            {
                progress.Report(new GpuOptionsStarted());
            }

            foreach (var option in card.Options.Where(o => o != GpuOption.PhysX && result is InstallResult.Installed or InstallResult.RebootRequired))
            {
                Add(next++, OptionEntry(entry, option) with { Id = history.Current.NewId(DateTimeOffset.Now) });
            }
        }

        UpdateOutcome Outcome(UpdateStop stop) => new([.. entries.Values], stop);

        UpdateOutcome Cancelled()
        {
            foreach (int i in Enumerable.Range(0, count).Where(i => !entries.ContainsKey(i)))
            {
                Record(i, InstallResult.Failed, Updater.CancelledReason);
            }

            return Outcome(UpdateStop.Cancelled);
        }

        // WHY like the engine: several downloads and checks at a time next to the restore point, installs one by one, the
        // first one that is ready, network drivers last.
        using var slots = new SemaphoreSlim(options.MaxParallelDownloads);
        var restore = MakeRestorePointAsync(options, progress, ct);
        async Task ReadyAsync(int i)
        {
            var device = i < plan.Count ? plan[i].Device : cards[i - plan.Count].Check.Gpu.Device;
            await slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                progress.Report(new DownloadStarted(i, count, device));
                long size = Math.Max(1, ((i < plan.Count ? plan[i].Best!.Candidate.SizeBytes : cards[i - plan.Count].Check.Offer!.SizeBytes) ?? 0) >> 20);
                await DownloadAsync(size, Math.Min(15, 2 + (size / 20.0)), p => progress.Report(new DownloadProgressed(i, p)), ct).ConfigureAwait(false);
                progress.Report(new DownloadFinished(i, new PackageDownload(new Uri("https://catalog.s.download.windowsupdate.com/preview.cab"), "preview.cab", new byte[32], null), size << 20));
            }
            finally
            {
                slots.Release();
            }

            progress.Report(new VerifyStarted(i));
            await Wait(1.5, ct).ConfigureAwait(false);
            progress.Report(EndingOf(i) is { Result: InstallResult.Failed } failed
                ? new NotGoingIn(i, failed.Message ?? "")
                : new PackageVerified(i, "preview.inf", "Microsoft Windows Hardware Compatibility Publisher"));
        }

        Ending? EndingOf(int i) => i < plan.Count
            ? _pc.Rows.First(r => r.Device.InstanceId == plan[i].Device.InstanceId).Ending
            : _pc.Cards.First(c => c.Device.InstanceId == cards[i - plan.Count].Check.Gpu.Device.InstanceId).Ending;

        var ready = Enumerable.Range(0, count).ToDictionary(i => i, ReadyAsync);
        bool IsNetwork(int i) => i < plan.Count && InstallPlan.WaitsForAllDownloads(plan[i].Device.ClassName);
        try
        {
            while (ready.Count > 0)
            {
                var open = ready.Where(r => !IsNetwork(r.Key)).ToList();
                if (open.Count == 0)
                {
                    open = [.. ready];
                }

                await Task.WhenAny(open.Select(o => o.Value)).WaitAsync(ct).ConfigureAwait(false);
                int at = open.First(o => o.Value.IsCompleted).Key;
                await ready[at].ConfigureAwait(false);
                ready.Remove(at);
                if (!await restore.ConfigureAwait(false))
                {
                    return Cancelled();
                }

                ct.ThrowIfCancellationRequested();
                var ending = EndingOf(at);
                if (ending is not { Result: InstallResult.Failed })
                {
                    progress.Report(at < plan.Count
                        ? new InstallStarted(at, count, plan[at].Device, plan[at].Best!.Candidate.Version)
                        : new GpuInstallStarted(cards[at - plan.Count].Check.Gpu.Device, cards[at - plan.Count].Check.Offer!.Version));
                    await Wait(at < plan.Count ? 4 : 12, CancellationToken.None).ConfigureAwait(false);
                }

                Record(at, ending?.Result ?? InstallResult.Installed, ending?.Message);
                if (at >= plan.Count)
                {
                    progress.Report(new CardFinished(at));
                }
            }

            progress.Report(new LookingForMore());
            await Wait(2, ct).ConfigureAwait(false);
            progress.Report(new MoreFound(next, []));
            progress.Report(new RunEnding());
            await Wait(2, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Cancelled();
        }

        return Outcome(UpdateStop.Completed);
    }

    private static HistoryEntry CardEntry(HistoryFile history, GpuCheck check, InstallResult result, string? message)
    {
        var card = _pc.Cards.First(c => c.Device.InstanceId == check.Gpu.Device.InstanceId);
        var candidate = new DriverCandidate
        {
            Source = check.Offer!.Name,
            Id = "",
            Title = check.Offer.Name,
            Version = DriverVersion.ParseOrNull(card.NewVersion)!.Value,
            Date = check.Offer.Date,
            Provider = GpuRow.VendorName(check.Offer.Vendor),
        };
        return EntryFor(history, check.Gpu.Device, candidate, check.Gpu.Device.HardwareIds[0], result, message);
    }

    private static HistoryEntry EntryFor(HistoryFile history, Device device, DriverCandidate offer, string matchedId, InstallResult result, string? message)
    {
        var old = device.Driver;
        bool changed = result is InstallResult.Installed or InstallResult.RebootRequired;
        if (changed)
        {
            _changed[device.InstanceId] = new InstalledDriver { Version = offer.Version.ToString(), Date = offer.Date, Provider = offer.Provider, InfPath = "oem99.inf", MatchingDeviceId = matchedId };
        }

        string id = history.Current.NewId(DateTimeOffset.Now);
        return new HistoryEntry(
            id, DateTimeOffset.Now, device.InstanceId, device.DisplayName, matchedId,
            new HistoryDriver(old?.Version, old?.Date, old?.Provider, old?.InfPath),
            new HistoryDriver(offer.Version.ToString(), offer.Date, offer.Provider, "oem99.inf"),
            changed && old is not null ? id : null, $"{offer.Source} {offer.Id}", result, message, changed ? 42 : null,
            Kind: PackageNames.KindOf(device, offer).ToString(), Signer: "Microsoft Windows Hardware Compatibility Publisher");
    }

    private static async Task<(IReadOnlyList<GpuCheck> Checks, bool Laptop)> CheckGraphicsAsync(
        IReadOnlyList<Device>? devices, GpuChannels channels, InstallHistory? history, Action<string> log, CancellationToken ct)
    {
        await Wait(4, ct).ConfigureAwait(false);
        var checks = new List<GpuCheck>();
        foreach (var card in _pc.Cards)
        {
            var device = Now(card.Device);
            var gpu = GpuDevices.From(device)!;
            var channel = channels.For(gpu.Vendor);
            bool installed = card.Offer is not null && device.Driver?.Version == card.NewVersion;
            checks.Add(new GpuCheck(gpu, channel, card.Offer is { } offer ? offer with { Channel = channel } : null, installed ? GpuUpdateState.UpToDate : card.State, card.AmdBuild, card.Error, card.Earlier)
            {
                AmdVersion = installed && gpu.Vendor == GpuVendor.Amd ? card.Offer!.Version : card.AmdVersion,
                Failure = card.Error is null ? null : new SourceFailure(GpuRow.VendorName(gpu.Vendor), _pc.Offline ? SourceProblem.NoAnswer : SourceProblem.ServerError) { Technical = card.Error ?? "" },
                MayHaveInternet = !_pc.Offline,
            });
        }

        return (GpuChecker.WithOtherCards(checks), _pc.Laptop);
    }

    private static Task<UpdateOutcome> UpdateGraphicsAsync(CardPlan card, HistoryFile history, UpdateOptions options, IProgress<UpdateEvent> progress, CancellationToken ct) =>
        UpdateAsync([], [card], null!, null, null!, history, options, progress, _ => { }, ct);

    private static (RollbackPlan? Plan, RollbackProblem? Problem) PrepareRollback(InstallHistory history, string id)
    {
        Pause(2);
        var entry = history.Entries.First(e => e.Id == id);
        return (new RollbackPlan(entry, @"C:\preview\old.inf", DriverVersion.ParseOrNull(entry.Old.Version)!.Value), null);
    }

    private static RollbackOutcome RollBack(RollbackPlan plan, HistoryFile history)
    {
        Pause(4);
        var entry = plan.Entry;
        _changed[entry.DeviceInstanceId] = new InstalledDriver { Version = entry.Old.Version, Date = entry.Old.Date, Provider = entry.Old.Provider, InfPath = entry.Old.InfName };
        var rollback = entry with
        {
            Id = history.Current.NewId(DateTimeOffset.Now),
            Time = DateTimeOffset.Now,
            Old = entry.New,
            New = entry.Old,
            BackupFolder = null,
            Source = Rollback.SourcePrefix + entry.Id,
            Result = InstallResult.RolledBack,
            Message = null,
            RestorePoint = null,
        };
        history.Add(rollback);
        return new RollbackOutcome(rollback, RebootRequired: false);
    }

    /// <summary>One of each ending: a restart, a failure, done.</summary>
    private static HistoryEntry OptionEntry(HistoryEntry driver, GpuOption option)
    {
        var none = new HistoryDriver(null, null, null, null);
        var (result, message) = option switch
        {
            GpuOption.OverlaysOff => (InstallResult.RebootRequired, Updater.RestartReason),
            GpuOption.AnselOff => (InstallResult.Failed, "Ansel did not change"),
            _ => (InstallResult.Installed, (string?)null),
        };
        return driver with
        {
            Old = none,
            New = none,
            BackupFolder = null,
            Result = result,
            Message = message,
            Option = new HistoryOption(option.ToString(), [.. (GpuSetting.Of(option)?.Values ?? []).Select(v => new HistoryValue(v.Name, null, v.Value))]),
        };
    }

    /// <summary>PhysX is on the preview PC until it is uninstalled.</summary>
    private static bool _physX = true;

    /// <summary>AMD's own setup has installed AMD Software. WHY by the card: so that both states show on one preview PC.</summary>
    private static bool HasMakersApp(GpuDevice card) => !card.Device.DisplayName.Contains("6800", StringComparison.Ordinal);

    /// <summary>Another program removed AMD's noise suppression on the preview PC, until it is brought back.</summary>
    private static bool _noiseGone = true;

    /// <summary>
    /// From the history, as <see cref="FindOptionChanges"/>, plus one option of each maker as another program could leave it,
    /// so that the notes show: AMD's noise suppression disabled outside DYDUŚ, NVIDIA's Ansel that can't be read.
    /// </summary>
    private static IReadOnlyList<GpuOptionStatus> ReadOptionStates(GpuDevice card, InstallHistory history)
    {
        Pause(0.5);
        return [.. GpuOptions.For(card.Vendor).Select(o =>
            o == GpuOption.PhysX ? (_physX ? new GpuOptionStatus(o, GpuOptionState.On, ByDydus: false, GpuOptionStateNote.Installed) : new GpuOptionStatus(o, GpuOptionState.Off, ByDydus: false))
            : o == GpuOption.AmdSoftware && HasMakersApp(card) ? new GpuOptionStatus(o, GpuOptionState.On, ByDydus: false, GpuOptionStateNote.MakersSetup)
            : history.Entries.Any(e => GpuOptionRun.OptionOf(e) == o && GpuOptionRun.CanUndo(history, e)) ? new GpuOptionStatus(o, GpuOptionState.On, ByDydus: true, o == GpuOption.AmdSoftware ? GpuOptionStateNote.Installed : GpuOptionStateNote.None)
            : o == GpuOption.NoiseSuppressionOff && _noiseGone ? new GpuOptionStatus(o, GpuOptionState.On, ByDydus: false)
            : o == GpuOption.AnselOff ? new GpuOptionStatus(o, GpuOptionState.Unknown, ByDydus: false, GpuOptionStateNote.CannotRead)
            : new GpuOptionStatus(o, GpuOptionState.Off, ByDydus: false))];
    }

    /// <summary>WHY from the history alone: the preview PC has no settings to read.</summary>
    private static IReadOnlyList<GpuOptionChange> FindOptionChanges(GpuDevice card, IReadOnlyList<GpuOption> chosen, InstallHistory history)
    {
        Pause(1);
        return [.. GpuOptions.For(card.Vendor)
            .Where(o => o == GpuOption.AmdSoftware && HasMakersApp(card) ? false : o == GpuOption.PhysX ? _physX && !chosen.Contains(o) : o == GpuOption.NoiseSuppressionOff && _noiseGone ? !chosen.Contains(o) : chosen.Contains(o) != history.Entries.Any(e => GpuOptionRun.OptionOf(e) == o && GpuOptionRun.CanUndo(history, e)))
            .Select(o => new GpuOptionChange(o, chosen.Contains(o)))];
    }

    /// <summary>AMD still offers the release of the card without an update; the other card's older one is gone.</summary>
    private static async Task<AmdPartOffer?> FindPartOfferAsync(GpuDevice card, IReadOnlyList<GpuOptionChange> changes, InstallHistory history, CancellationToken ct)
    {
        var parts = changes
            .Where(c => c is { Option: GpuOption.AmdSoftware, Apply: true } || (_noiseGone && c is { Option: GpuOption.NoiseSuppressionOff, Apply: false }))
            .Select(c => c.Option)
            .ToList();
        if (parts.Count == 0)
        {
            return null;
        }

        await Wait(1, ct).ConfigureAwait(false);
        var offer = _pc.Cards.Select(c => c.Offer).FirstOrDefault(o => o?.Vendor == GpuVendor.Amd);
        return new AmdPartOffer(parts, card.Device.DisplayName.Contains("6800", StringComparison.Ordinal) ? offer : null, null);
    }

    private static async Task<UpdateOutcome> ApplyOptionsAsync(GpuDevice card, IReadOnlyList<GpuOptionChange> changes, GpuDriverOffer? parts, HistoryFile history, UpdateOptions options, IProgress<UpdateEvent> progress, CancellationToken ct)
    {
        try
        {
            if (parts is not null)
            {
                progress.Report(new DownloadStarted(0, 1, card.Device));
                await DownloadAsync((parts.SizeBytes ?? 0) >> 20, 8, p => progress.Report(new DownloadProgressed(0, p)), ct).ConfigureAwait(false);
                progress.Report(new VerifyStarted(0));
                await Wait(2, ct).ConfigureAwait(false);
                progress.Report(new GpuPackageExtracting(card.Device));
                await Wait(2, ct).ConfigureAwait(false);
            }

            if (!await MakeRestorePointAsync(options, progress, ct).ConfigureAwait(false))
            {
                return new UpdateOutcome([], UpdateStop.Cancelled);
            }
        }
        catch (OperationCanceledException)
        {
            return new UpdateOutcome([], UpdateStop.Cancelled);
        }

        progress.Report(new GpuOptionsStarted());
        var none = new HistoryDriver(null, null, null, null);
        var entries = new List<HistoryEntry>();
        foreach (var change in changes)
        {
            if (change is { Option: GpuOption.AmdSoftware, Apply: true })
            {
                progress.Report(new GpuAppInstallStarted());
                Pause(5);
            }

            Pause(1);
            HistoryEntry entry;
            if (change.Apply)
            {
                var on = new HistoryEntry(history.Current.NewId(DateTimeOffset.Now), DateTimeOffset.Now, card.Device.InstanceId, card.Device.DisplayName, card.Device.HardwareIds[0], none, none, null, "Advanced options", InstallResult.Installed, null, 41);
                entry = OptionEntry(on, change.Option);
                history.Add(entry);
            }
            else if (change.Option == GpuOption.PhysX || (change.Option == GpuOption.NoiseSuppressionOff && _noiseGone))
            {
                (_physX, _noiseGone) = (_physX && change.Option != GpuOption.PhysX, _noiseGone && change.Option == GpuOption.PhysX);
                var off = new HistoryEntry(history.Current.NewId(DateTimeOffset.Now), DateTimeOffset.Now, card.Device.InstanceId, card.Device.DisplayName, card.Device.HardwareIds[0], none, none, null, change.Option == GpuOption.PhysX ? GpuOptionRun.PhysXSource : GpuOptionRun.OutsideSource, InstallResult.RolledBack, null, 41);
                entry = OptionEntry(off, change.Option) with { Result = InstallResult.RolledBack, Message = null };
                history.Add(entry);
            }
            else
            {
                entry = UndoOption(history, history.Current.Entries.Last(e => GpuOptionRun.OptionOf(e) == change.Option)).Entry;
            }

            entries.Add(entry);
            progress.Report(new EntryRecorded(entries.Count - 1, entry));
        }

        progress.Report(new RunEnding());
        return new UpdateOutcome(entries, UpdateStop.Completed);
    }

    private static RollbackOutcome UndoOption(HistoryFile history, HistoryEntry entry)
    {
        Pause(2);
        bool restart = GpuOptionRun.OptionOf(entry) == GpuOption.OverlaysOff;
        var undone = entry with
        {
            Id = history.Current.NewId(DateTimeOffset.Now),
            Time = DateTimeOffset.Now,
            Source = Rollback.SourcePrefix + entry.Id,
            Result = InstallResult.RolledBack,
            Message = restart ? Updater.RestartReason : null,
        };
        history.Add(undone);
        return new RollbackOutcome(undone, restart);
    }

    private static DateOnly Day(string text) => DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
#endif
