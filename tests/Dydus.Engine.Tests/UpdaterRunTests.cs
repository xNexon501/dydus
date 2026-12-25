using System.ComponentModel;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Sources;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine.Tests;

/// <summary>
/// The install loop decides what gets installed and what the history says. Pinned here: nothing installs without a
/// restore point (or the user's consent) and a backup, a GPU never gets an INF driver, cancelling stops between
/// packages, and one failed item never ends the run.
/// </summary>
public sealed class UpdaterRunTests : IDisposable
{
    private const string Catalog = "Microsoft Update Catalog 1";
    private static readonly RestorePointHandle _point = new(7, CreatedHere: true);

    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;
    private readonly HistoryFile _history;

    public UpdaterRunTests() => _history = HistoryFile.OpenUnchecked(Path.Combine(_dir, "history.json"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static Device Device(int n, string className = "System", string vendor = "8086", string version = "1.0.0.0") => new()
    {
        InstanceId = $"PCI\\VEN_{vendor}&DEV_000{n}\\{n}",
        FriendlyName = $"Device {n}",
        ClassName = className,
        HardwareIds = [$"PCI\\VEN_{vendor}&DEV_000{n}"],
        Driver = new InstalledDriver { Version = version, InfPath = $"oem{n}.inf" },
    };

    private static DeviceUpdateCheck Item(Device device) => new(
        device,
        UpdateStatus.UpdateAvailable,
        new DriverOffer(
            new DriverCandidate { Source = "Microsoft Update Catalog", Id = "1", Title = "Driver", Version = new DriverVersion(2, 0, 0, 0), Date = new DateOnly(2026, 1, 1) },
            device.HardwareIds[0],
            0),
        ManualOnly: false,
        Rejected: []);

    private static Updater.Fetched Fetched(DeviceUpdateCheck item) => new(item.Best!, $"C:\\work\\{item.Device.FriendlyName}.cab", Catalog);

    internal static DownloadRun<Updater.Fetched> Downloads(params Task<Updater.Fetched>[] items) =>
        new(items, Task.WhenAll(items).ContinueWith(_ => { }, TaskScheduler.Default));

    private static Task<RestorePointStep> Ready => Task.FromResult(new RestorePointStep(_point));

    /// <summary>Fake Windows: devices by instance ID, an install moves the device to the offered version.</summary>
    private sealed class FakeWindows
    {
        public FakeWindows(params Device[] devices) => Devices = [.. devices];

        public List<Device> Devices { get; }

        public List<string> Log { get; } = [];

        public IReadOnlyList<string> Installs => [.. Log.Where(l => l.StartsWith("install", StringComparison.Ordinal))];

        public Func<Device, (VerifiedPackage?, string?)>? PrepareAnswer { get; init; }

        public Exception? BackupError { get; init; }

        public string? StageError { get; init; }

        public Exception? ScanAfterInstallError { get; init; }

        public Action? OnInstall { get; init; }

        public InstallAttempt? ExtensionAnswer { get; init; }

        /// <summary>Windows' answer instead of installing the driver.</summary>
        public InstallAttempt? UpdateAnswer { get; init; }

        /// <summary>What Windows' own log has about each install.</summary>
        public string WindowsLog { get; init; } = "";

        /// <summary>Whether this Windows always records add-ons.</summary>
        public bool RecordsAddons { get; init; }

        /// <summary>What Windows records on the first device after an extension install.</summary>
        public string? ExtensionRecord { get; init; }

        /// <summary>What Windows finishes on its own when it is waited for.</summary>
        public Action? OnWait { get; init; }

        private bool _installed;

        private void Note(string call)
        {
            // WHY a lock: packages are checked next to the installs.
            lock (Log)
            {
                Log.Add(call);
            }
        }

        private IReadOnlyList<Device> Scan() => _installed && ScanAfterInstallError is { } error ? throw error : [.. Devices];

        public Updater.InstallCalls InstallCalls => new(
            Scan,
            id => Scan().FirstOrDefault(d => d.InstanceId == id),
            () => OnWait?.Invoke(),
            (fetched, device, _) =>
            {
                Note($"prepare {device.FriendlyName}");
                return PrepareAnswer?.Invoke(device) ?? (new VerifiedPackage($"C:\\work\\{device.FriendlyName}\\a.inf", fetched.Offer, "C:\\work"), null);
            },
            (device, entryId) =>
            {
                Note($"backup {device.FriendlyName}");
                return BackupError is { } error ? throw error : $"C:\\backup\\{entryId}";
            },
            addon =>
            {
                Note($"stage {Path.GetFileName(addon)}");
                return StageError;
            },
            (hardwareId, inf, now) =>
            {
                // Like Windows: onto every device with the ID.
                var devices = Devices.Where(d => d.HardwareIds.Contains(hardwareId)).ToList();
                Note($"install {string.Join(" + ", devices.Select(d => d.FriendlyName))}");
                if (UpdateAnswer is { } answer)
                {
                    return answer;
                }

                foreach (var device in devices)
                {
                    Devices[Devices.IndexOf(device)] = device with { Driver = (device.Driver ?? new InstalledDriver()) with { Version = "2.0.0.0" } };
                }

                _installed = true;
                OnInstall?.Invoke();
                return new InstallAttempt(InstallOutcome.Installed, RebootRequired: false, Error: null);
            },
            (_, inf) =>
            {
                Note($"extension {Path.GetFileName(inf)}");
                var attempt = ExtensionAnswer ?? new InstallAttempt(InstallOutcome.Installed, RebootRequired: false, Error: null);
                if (attempt.Outcome == InstallOutcome.Installed && ExtensionRecord is { } record)
                {
                    Devices[0] = Devices[0] with { ExtensionConfigurations = [record] };
                }

                return attempt;
            },
            devices => RecordsAddons || devices.Any(d => d.ExtensionConfigurations.Count > 0))
        {
            // WHY one: then the packages are ready in plan order, and a test can say what goes in first.
            ParallelChecks = 1,
            MissingWait = TimeSpan.Zero,
            WatchWindowsLog = () => () => WindowsLog,
        };
    }

    private sealed class Events : IProgress<UpdateEvent>
    {
        public List<UpdateEvent> All { get; } = [];

        public Action<UpdateEvent>? On { get; set; }

        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Report(UpdateEvent value)
        {
            lock (All)
            {
                All.Add(value);
            }

            On?.Invoke(value);

            if (value is WaitingForDownloads)
            {
                Waiting.TrySetResult();
            }
        }
    }

    private async Task<UpdateOutcome> Run(
        IReadOnlyList<DeviceUpdateCheck> plan,
        DownloadRun<Updater.Fetched> downloads,
        FakeWindows windows,
        Task<RestorePointStep>? restore = null,
        bool intelGraphics = false,
        IProgress<UpdateEvent>? events = null,
        CancellationTokenSource? stop = null,
        MoreWork? more = null,
        params ICardInstall[] cards)
    {
        var ct = stop?.Token ?? TestContext.Current.CancellationToken;
        await using var loop = new InstallLoop(
            windows.InstallCalls, restore ?? Ready, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), _history, events, more, ct, ct);
        loop.Add(plan, downloads, intelGraphics);
        foreach (var card in cards)
        {
            loop.Add(card);
        }

        return await loop.RunAsync();
    }

    [Fact]
    public async Task Install_BackupBeforeTheInstall_EntryKeepsTheBackupAndThePoint()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device);

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal(["prepare Device 1", "backup Device 1", "install Device 1"], windows.Log);
        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Installed, entry.Result);
        Assert.StartsWith("C:\\backup\\", entry.BackupFolder, StringComparison.Ordinal);
        Assert.Equal(7L, entry.RestorePoint);
        Assert.Equal("1.0.0.0", entry.Old.Version);
        Assert.Equal("Microsoft Windows Hardware Compatibility Publisher", entry.Signer);
        Assert.Equal(UpdateStop.Completed, outcome.Stop);
        Assert.Single(_history.Current.Entries);
        Assert.Equal(entry.Signer, Assert.Single(HistoryFile.OpenUnchecked(_history.Path).Current.Entries).Signer);
    }

    /// <summary>Windows' own log goes with the driver it is about, not with a later one that was never handed to Windows.</summary>
    [Fact]
    public async Task ADriverThatDidNotGoIn_BringsWhatWindowsLogged()
    {
        var refused = Item(Device(1));
        var notDownloaded = Item(Device(2));
        var windows = new FakeWindows(refused.Device, notDownloaded.Device)
        {
            UpdateAnswer = new InstallAttempt(InstallOutcome.NotBetter, RebootRequired: false, Error: null),
            WindowsLog = "!    dvs: No better matching drivers found",
        };
        var events = new Events();

        await Run([refused, notDownloaded], Downloads(Task.FromResult(Fetched(refused)), Task.FromException<Updater.Fetched>(new SourceException("Download failed"))), windows, events: events);

        var logged = Assert.Single(events.All.OfType<WindowsLogged>());
        Assert.Equal(new WindowsLogged(0, "!    dvs: No better matching drivers found"), logged);
        Assert.EndsWith("shortened:\n!    dvs: No better matching drivers found", LogLines.Event(logged), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADriverThatWentIn_BringsNoLogOfWindows()
    {
        var item = Item(Device(1));
        var events = new Events();

        await Run([item], Downloads(Task.FromResult(Fetched(item))), new FakeWindows(item.Device) { WindowsLog = "!    a warning" }, events: events);

        Assert.Empty(events.All.OfType<WindowsLogged>());
    }

    /// <summary>A PC maker's catalog can list another version than the package's INF; the rule after a rollback needs both.</summary>
    [Fact]
    public async Task Install_TheSourceListedAnotherVersionThanTheInf_EntryKeepsBoth()
    {
        var item = Item(Device(1));
        var listed = item with { Best = item.Best! with { Candidate = item.Best.Candidate with { Version = new DriverVersion(2, 5, 0, 0) } } };
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (new VerifiedPackage("C:\\work\\a.inf", item.Best!, "C:\\work"), null) };

        var entry = Assert.Single((await Run([listed], Downloads(Task.FromResult(Fetched(listed))), windows)).Entries);

        Assert.Equal("2.0.0.0", entry.New.Version);
        Assert.Equal("2.5.0.0", entry.OfferedVersion);
    }

    [Fact]
    public async Task Install_SameVersionInTheSourceAndTheInf_IsKeptOnce()
    {
        var item = Item(Device(1));

        var entry = Assert.Single((await Run([item], Downloads(Task.FromResult(Fetched(item))), new FakeWindows(item.Device))).Entries);

        Assert.Null(entry.OfferedVersion);
        Assert.DoesNotContain("offeredVersion", _history.Current.Serialize(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Addons_GoIntoTheDriverStoreAfterTheBackupAndBeforeTheDriver()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (WithAddons(item), null) };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal(["prepare Device 1", "backup Device 1", "stage ext.inf", "stage swc.inf", "install Device 1"], windows.Log);
        Assert.Null(Assert.Single(outcome.Entries).Message);
    }

    [Fact]
    public async Task AddonNotAccepted_DriverIsStillInstalledAndTheEntrySaysSo()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (WithAddons(item), null), StageError = "no" };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Installed, entry.Result);
        Assert.Equal("Windows did not accept the add-on ext.inf: no; Windows did not accept the add-on swc.inf: no", entry.Message);
    }

    [Fact]
    public async Task UnusableAddon_IsNotStaged_DriverIsStillInstalledAndTheEntrySaysSo()
    {
        var item = Item(Device(1));
        var package = new VerifiedPackage(@"C:\work\a.inf", item.Best!, @"C:\work") { UnusableAddons = [("ext.inf", "damaged")] };
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (package, null) };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal(["prepare Device 1", "backup Device 1", "install Device 1"], windows.Log);
        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Installed, entry.Result);
        Assert.Equal("the add-on ext.inf was not restored: damaged", entry.Message);
    }

    [Fact]
    public async Task BackupFailed_NoAddonReachesTheDriverStore()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (WithAddons(item), null), BackupError = new IOException("full") };

        await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal(["prepare Device 1", "backup Device 1"], windows.Log);
    }

    private static DeviceUpdateCheck AddonItem(Device device, params string[] infs)
    {
        var offers = infs.Select(inf => new DriverOffer(
            new DriverCandidate { Source = "Driver backup", Id = inf, Title = inf, Version = new DriverVersion(3, 0, 0, 0), Date = new DateOnly(2026, 1, 1), HardwareIds = [device.HardwareIds[0]] },
            device.HardwareIds[0],
            0)).ToList();
        return Item(device) with { Best = offers[0], MissingAddons = offers };
    }

    private static VerifiedPackage AddonsOnly(DeviceUpdateCheck item) =>
        new(@"C:\work\ext.inf", item.Best!, @"C:\work")
        {
            Extensions = [.. item.MissingAddons.Select(a => (Path.Combine("addon1", a.Candidate.Title), a))],
            AddonInfs = [Path.Combine("addon2", "swc.inf")],
        };

    [Fact]
    public async Task AddonOnly_ComponentsThenExtension_DriverAndItsBackupUntouched()
    {
        var item = AddonItem(Device(1), "ext.inf");
        var windows = new FakeWindows(item.Device)
        {
            PrepareAnswer = _ => (AddonsOnly(item), null),
            ExtensionRecord = $"oem9.inf:{item.Device.HardwareIds[0]},Install,01/01/2026,3.0.0.0",
        };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal(["prepare Device 1", "stage swc.inf", "extension ext.inf"], windows.Log);
        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Installed, entry.Result);
        Assert.Equal("ext 3.0.0.0", entry.Addon);
        Assert.Equal(entry.Old, entry.New);
        Assert.Null(entry.BackupFolder);
        Assert.Null(entry.Message);
    }

    /// <summary>The other device of the same kind already got it, or Windows Update was faster.</summary>
    [Fact]
    public async Task AddonOnly_WindowsHasItAlready_IsKept()
    {
        var item = AddonItem(Device(1), "ext.inf");
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (AddonsOnly(item), null), ExtensionAnswer = new InstallAttempt(InstallOutcome.NotBetter, false, null) };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal(InstallResult.KeptCurrent, Assert.Single(outcome.Entries).Result);
    }

    [Fact]
    public async Task AddonOnly_SuccessWithoutARecordOnTheDevice_IsAFailure()
    {
        var item = AddonItem(Device(1), "ext.inf");
        var windows = new FakeWindows(item.Device)
        {
            PrepareAnswer = _ => (AddonsOnly(item), null),
            ExtensionRecord = $"oem9.inf:{item.Device.HardwareIds[0]},Install,01/01/2025,2.0.0.0",
        };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Failed, entry.Result);
        Assert.Equal("ext.inf: Windows reported success, but the device does not have the add-on", entry.Message);
    }

    [Fact]
    public async Task AddonOnly_OneOfTwoUnusable_TheOtherGoesInAndTheEntryFails()
    {
        var (item, next) = (AddonItem(Device(1), "ext.inf", "other.inf"), Item(Device(2)));
        var package = AddonsOnly(item);
        package = package with { Extensions = [package.Extensions[0]], UnusableAddons = [("other.inf", "damaged")] };
        var windows = new FakeWindows(item.Device, next.Device)
        {
            PrepareAnswer = d => (d.InstanceId == item.Device.InstanceId ? package : new VerifiedPackage(@"C:\work\a.inf", next.Best!, @"C:\work"), null),
            ExtensionRecord = RecordOf(item.Device),
            ExtensionAnswer = new InstallAttempt(InstallOutcome.Installed, RebootRequired: true, null),
        };

        var outcome = await Run([item, next], Downloads(Task.FromResult(Fetched(item)), Task.FromResult(Fetched(next))), windows);

        Assert.True(outcome.RebootRequired);
        Assert.Contains("extension ext.inf", windows.Log);
        var entry = outcome.Entries[0];
        Assert.Equal(InstallResult.Failed, entry.Result);

        // In the saved history too, and only for the device with the add-on.
        Assert.Equal([true, null], _history.Current.Entries.Select(e => e.RestartNeeded));
        Assert.Equal("the add-on other.inf was not restored: damaged; restart Windows to finish the add-on that was installed", entry.Message);
    }

    private static string RecordOf(Device device, string inf = "oem9.inf") => $"{inf}:{device.HardwareIds[0]},Install,01/01/2026,3.0.0.0";

    /// <summary>A maker's other extension with the same ID and version must not pass for this one.</summary>
    [Fact]
    public async Task AddonOnly_OnlyTheRecordFromBeforeIsThere_IsAFailure()
    {
        var device = Device(1) with { ExtensionConfigurations = [RecordOf(Device(1))] };
        var item = AddonItem(device, "ext.inf");
        var windows = new FakeWindows(device) { PrepareAnswer = _ => (AddonsOnly(item), null), ExtensionRecord = RecordOf(device) };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal(InstallResult.Failed, Assert.Single(outcome.Entries).Result);
    }

    [Fact]
    public async Task AddonOnly_WindowsKeepsNoRecord_InstalledWithANote()
    {
        var item = AddonItem(Device(1), "ext.inf");
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (AddonsOnly(item), null) };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Installed, entry.Result);
        Assert.Contains("could not be checked", entry.Message, StringComparison.Ordinal);
    }

    /// <summary>Right after a reinstall no device has a record yet, and a new Windows would have made one.</summary>
    [Fact]
    public async Task AddonOnly_NoRecordOnAWindowsThatKeepsThem_IsAFailure()
    {
        var item = AddonItem(Device(1), "ext.inf");
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (AddonsOnly(item), null), RecordsAddons = true };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal(InstallResult.Failed, Assert.Single(outcome.Entries).Result);
    }

    [Fact]
    public async Task AddonOnly_DeviceGone_SaysSo()
    {
        var item = AddonItem(Device(1), "ext.inf");
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (AddonsOnly(item), null), ExtensionAnswer = new InstallAttempt(InstallOutcome.NoDevice, false, null) };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal("ext.inf: the device is no longer present", Assert.Single(outcome.Entries).Message);
    }

    [Fact]
    public async Task AddonOnly_OnlyATwinGotIt_TheDeviceHadItAlready()
    {
        // The fake records the add-on on its first device, the twin.
        var device = Device(1) with { ExtensionConfigurations = [RecordOf(Device(1))] };
        var item = AddonItem(device, "ext.inf");
        var twin = Device(2) with { HardwareIds = device.HardwareIds };
        var windows = new FakeWindows(twin, device) { PrepareAnswer = _ => (AddonsOnly(item), null), ExtensionRecord = RecordOf(device) };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.KeptCurrent, entry.Result);
        Assert.EndsWith($"Windows also added it to {twin.DisplayName}", entry.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddonOnly_FitsAStorageController_OnlyWhenThatOneIsPickedToo(bool picked)
    {
        var item = AddonItem(Device(1), "ext.inf");
        var storage = AddonItem(
            Device(2) with { HardwareIds = item.Device.HardwareIds, ClassGuid = new Guid("4d36e97b-e325-11ce-bfc1-08002be10318") }, "ext.inf");
        var windows = new FakeWindows(item.Device, storage.Device)
        {
            PrepareAnswer = d => (AddonsOnly(d.FriendlyName == "Device 1" ? item : storage), null),
            ExtensionRecord = RecordOf(item.Device),
        };
        DeviceUpdateCheck[] plan = picked ? [item, storage] : [item];

        var outcome = await Run(plan, Downloads([.. plan.Select(p => Task.FromResult(Fetched(p)))]), windows);

        Assert.Equal(picked ? InstallResult.Installed : InstallResult.Failed, outcome.Entries[0].Result);
        Assert.Equal(picked, windows.Log.Contains("extension ext.inf"));
    }

    /// <summary>Windows never applies an add-on that is only staged, and the next restore would offer the driver again.</summary>
    [Fact]
    public async Task DriverKept_ItsExtensionIsInstalledOnItsOwn()
    {
        var item = Item(Device(1));
        var extension = AddonItem(Device(1), "ext.inf").Best!;
        var package = WithAddons(item) with { DriverExtensions = [(Path.Combine("addon1", "ext.inf"), extension)] };
        var windows = new FakeWindows(item.Device)
        {
            PrepareAnswer = _ => (package, null),
            UpdateAnswer = new InstallAttempt(InstallOutcome.NotBetter, false, null),
            ExtensionRecord = RecordOf(item.Device),
        };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal("extension ext.inf", windows.Log[^1]);
        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.KeptCurrent, entry.Result);
        Assert.EndsWith("its add-on ext.inf was installed", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddonOnly_CancelledBefore_EntryStillNamesTheAddon()
    {
        var item = AddonItem(Device(1), "ext.inf");
        var cancelled = Task.FromResult(new RestorePointStep(null, UpdateStop.Cancelled));

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), new FakeWindows(item.Device), cancelled);

        Assert.Equal("ext 3.0.0.0", Assert.Single(outcome.Entries).Addon);
    }

    private static VerifiedPackage WithAddons(DeviceUpdateCheck item) =>
        new(@"C:\work\a.inf", item.Best!, @"C:\work") { AddonInfs = [Path.Combine("addon1", "ext.inf"), Path.Combine("addon2", "swc.inf")] };

    [Fact]
    public async Task DownloadFailed_RecordedWithItsError_NextItemStillInstalled()
    {
        var first = Item(Device(1));
        var second = Item(Device(2));
        var windows = new FakeWindows(first.Device, second.Device);

        var outcome = await Run(
            [first, second],
            Downloads(Task.FromException<Updater.Fetched>(new IOException("hash mismatch")), Task.FromResult(Fetched(second))),
            windows);

        Assert.Equal([InstallResult.Failed, InstallResult.Installed], outcome.Entries.Select(e => e.Result));
        Assert.Equal("hash mismatch", outcome.Entries[0].Message);
        Assert.Null(outcome.Entries[0].BackupFolder);
        Assert.Equal(["prepare Device 2", "backup Device 2", "install Device 2"], windows.Log);
    }

    [Fact]
    public async Task DownloadTimedOut_SaysSo_NotCancelled()
    {
        var item = Item(Device(1));

        var outcome = await Run([item], Downloads(Task.FromException<Updater.Fetched>(new TaskCanceledException())), new FakeWindows(item.Device));

        Assert.Equal("the download timed out", Assert.Single(outcome.Entries).Message);
        Assert.Equal(UpdateStop.Completed, outcome.Stop);
    }

    [Fact]
    public async Task NoRestorePoint_NothingInstalled_EveryItemSaysWhy()
    {
        var first = Item(Device(1));
        var second = Item(Device(2));
        var windows = new FakeWindows(first.Device, second.Device);
        var failed = Task.FromResult(new RestorePointStep(null, UpdateStop.NoRestorePoint, RestorePointResult.Failed, "disk full"));

        var outcome = await Run(
            [first, second],
            Downloads(Task.FromResult(Fetched(first)), Task.FromException<Updater.Fetched>(new IOException("not in the catalog"))),
            windows,
            failed);

        Assert.Equal(UpdateStop.NoRestorePoint, outcome.Stop);
        Assert.Equal("disk full", outcome.RestorePointError);
        Assert.DoesNotContain(windows.Log, c => c.StartsWith("install", StringComparison.Ordinal) || c.StartsWith("backup", StringComparison.Ordinal));
        Assert.All(outcome.Entries, e => Assert.Equal(InstallResult.Failed, e.Result));

        // WHY the download's own error for the second: it failed before the run stopped, and must say so.
        Assert.Equal([Updater.NoRestorePointReason, "not in the catalog"], outcome.Entries.Select(e => e.Message));
    }

    [Fact]
    public async Task RestorePointQuestionCancelled_NothingInstalled_RunCancelled()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device);
        var cancelled = Task.FromResult(new RestorePointStep(null, UpdateStop.Cancelled));

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows, cancelled);

        Assert.Equal(UpdateStop.Cancelled, outcome.Stop);
        Assert.Equal(Updater.CancelledReason, Assert.Single(outcome.Entries).Message);
        Assert.DoesNotContain(windows.Log, c => c.StartsWith("install", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancelDuringAnInstall_ThatInstallFinishes_TheRestIsRecordedAsCancelled()
    {
        using var stop = new CancellationTokenSource();
        var first = Item(Device(1));
        var second = Item(Device(2));
        var windows = new FakeWindows(first.Device, second.Device) { OnInstall = stop.Cancel };

        var outcome = await Run([first, second], Downloads(Task.FromResult(Fetched(first)), Task.FromResult(Fetched(second))), windows, stop: stop);

        Assert.Equal(UpdateStop.Cancelled, outcome.Stop);
        Assert.Equal([InstallResult.Installed, InstallResult.Failed], outcome.Entries.Select(e => e.Result));
        Assert.Equal(Updater.CancelledReason, outcome.Entries[1].Message);
        Assert.Equal(1, windows.Log.Count(c => c.StartsWith("install", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Gpu_NeverGetsAWindowsDriverPackage()
    {
        var gpu = Item(Device(1, className: "Display", vendor: "10DE"));
        var windows = new FakeWindows(gpu.Device);

        var outcome = await Run([gpu], Downloads(Task.FromResult(Fetched(gpu))), windows);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Failed, entry.Result);
        Assert.StartsWith("graphics cards are updated only with their vendor's package", entry.Message, StringComparison.Ordinal);
        Assert.Empty(windows.Log);
    }

    [Fact]
    public async Task Gpu_IntelFromTheGpuTab_IsLetThrough_OthersAreNot()
    {
        var intel = Item(Device(1, className: "Display", vendor: "8086"));
        var nvidia = Item(Device(2, className: "Display", vendor: "10DE"));
        var windows = new FakeWindows(intel.Device, nvidia.Device);

        var outcome = await Run([intel, nvidia], Downloads(Task.FromResult(Fetched(intel)), Task.FromResult(Fetched(nvidia))), windows, intelGraphics: true);

        Assert.Equal([InstallResult.Installed, InstallResult.Failed], outcome.Entries.Select(e => e.Result));
        Assert.DoesNotContain("install Device 2", windows.Log);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProblemAfterTheInstall_StaysInstalledWithAWarning(bool intelGraphics)
    {
        var item = Item(intelGraphics ? Device(1, className: "Display", vendor: "8086") with { ProblemCode = 43 } : Device(1) with { ProblemCode = 43 });
        var windows = new FakeWindows(item.Device);

        var entry = Assert.Single((await Run([item], Downloads(Task.FromResult(Fetched(item))), windows, intelGraphics: intelGraphics)).Entries);

        Assert.Equal(InstallResult.Installed, entry.Result);
        Assert.Contains("Code 43", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeviceGoneSinceTheCheck_NotInstalled()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows();

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        Assert.Equal("the device is no longer present", Assert.Single(outcome.Entries).Message);
        Assert.Equal(["prepare Device 1"], windows.Log);
    }

    [Fact]
    public async Task OtherDevicesShareTheMatchedId_NotInstalled()
    {
        var item = Item(Device(1));
        var twin = item.Device with { InstanceId = "PCI\\VEN_8086&DEV_0001\\twin" };
        var windows = new FakeWindows(item.Device, twin);

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Failed, entry.Result);
        Assert.Contains("share the ID", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(windows.Log, c => c.StartsWith("backup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BackupFailed_NotInstalled()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device) { BackupError = new UnauthorizedAccessException("denied") };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Failed, entry.Result);
        Assert.Equal("backup failed, not installed: denied", entry.Message);
        Assert.DoesNotContain("install Device 1", windows.Log);
    }

    [Fact]
    public async Task PackageNotAnUpdate_KeptCurrentWithTheReason_NoBackup()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device) { PrepareAnswer = _ => (null, "the INF is not newer") };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.KeptCurrent, entry.Result);
        Assert.Equal("the INF is not newer", entry.Message);
        Assert.Equal(["prepare Device 1"], windows.Log);
    }

    [Fact]
    public async Task PackageRefused_Failed_NextItemStillInstalled()
    {
        var first = Item(Device(1));
        var second = Item(Device(2));
        var windows = new FakeWindows(first.Device, second.Device)
        {
            PrepareAnswer = d => d.FriendlyName == "Device 1" ? throw new PackageVerificationException("not signed by Microsoft") : (null, null),
        };

        var outcome = await Run([first, second], Downloads(Task.FromResult(Fetched(first)), Task.FromResult(Fetched(second))), windows);

        Assert.Equal(InstallResult.Failed, outcome.Entries[0].Result);
        Assert.Equal("not signed by Microsoft", outcome.Entries[0].Message);
        Assert.Equal(2, outcome.Entries.Count);
        Assert.Null(outcome.Entries[0].UnusableIn);
    }

    /// <summary>Only a check that failed is marked: a full disk or a missing device says nothing about the package.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AMakersPackageThatFailsACheck_IsMarked(bool checkFailed)
    {
        var item = Item(Device(1));
        var candidate = item.Best!.Candidate with { Source = "Intel", Download = new PackageDownload(new Uri("https://downloads.example.com/p.exe"), "p.exe", null, null) };
        item = item with { Best = item.Best with { Candidate = candidate } };
        var windows = new FakeWindows(item.Device)
        {
            PrepareAnswer = _ => throw (checkFailed ? new PackageVerificationException("another container") : new IOException("disk full")),
        };

        var entry = Assert.Single((await Run([item], Downloads(Task.FromResult(Fetched(item))), windows)).Entries);

        Assert.Equal(InstallResult.Failed, entry.Result);
        Assert.Equal(checkFailed ? Dydus.Core.ProductInfo.Version : null, entry.UnusableIn);
    }

    [Fact]
    public async Task DeviceUnreadableAfterTheInstall_Failed_BackupKept()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device) { ScanAfterInstallError = new Win32Exception(5, "Access is denied.") };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Failed, entry.Result);
        Assert.StartsWith("the device could not be checked after the install", entry.Message, StringComparison.Ordinal);
        Assert.NotNull(entry.BackupFolder);
    }

    /// <summary>A network driver drops the connection, so it goes in last and only when nothing is downloaded any more.</summary>
    [Fact]
    public async Task NetworkDevice_GoesInAfterEverythingElse()
    {
        var network = Item(Device(1, className: "Net"));
        var other = Item(Device(2));
        var windows = new FakeWindows(network.Device, other.Device);
        var late = new TaskCompletionSource<Updater.Fetched>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new Events();

        var run = Run([network, other], Downloads(Task.FromResult(Fetched(network)), late.Task), windows, events: events);
        await events.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.DoesNotContain(windows.Installs, _ => true);
        late.SetResult(Fetched(other));
        var outcome = await run;

        Assert.Equal(["install Device 2", "install Device 1"], windows.Installs);
        Assert.All(outcome.Entries, e => Assert.Equal(InstallResult.Installed, e.Result));

        // WHY in plan order whatever went in first: the summary shows them like the list the user picked from.
        Assert.Equal(["Device 1", "Device 2"], outcome.Entries.Select(e => e.DeviceName));
    }

    [Fact]
    public async Task AReadyPackage_DoesNotWaitForAnEarlierOneThatIsStillDownloading()
    {
        var slow = Item(Device(1));
        var ready = Item(Device(2));
        var download = new TaskCompletionSource<Updater.Fetched>(TaskCreationOptions.RunContinuationsAsynchronously);
        var windows = new FakeWindows(slow.Device, ready.Device) { OnInstall = () => download.TrySetResult(Fetched(slow)) };

        await Run([slow, ready], Downloads(download.Task, Task.FromResult(Fetched(ready))), windows);

        Assert.Equal(["install Device 2", "install Device 1"], windows.Installs);
    }

    /// <summary>Equal devices: Windows puts the package on both at once, so both are backed up first and both are recorded.</summary>
    [Fact]
    public async Task TwinsInThePlan_OneInstall_ABackupAndAnEntryEach()
    {
        var first = Item(Device(1));
        var second = Item(Device(2) with { HardwareIds = first.Device.HardwareIds });
        var windows = new FakeWindows(first.Device, second.Device);

        var outcome = await Run([first, second], Downloads(Task.FromResult(Fetched(first)), Task.FromResult(Fetched(second))), windows);

        Assert.Equal(["install Device 1 + Device 2"], windows.Installs);
        Assert.Contains("backup Device 1", windows.Log);
        Assert.Contains("backup Device 2", windows.Log);
        Assert.Equal([InstallResult.Installed, InstallResult.Installed], outcome.Entries.Select(e => e.Result));
        Assert.Equal(2, outcome.Entries.Select(e => e.BackupFolder).Distinct().Count());
        Assert.Equal(2, outcome.Entries.Select(e => e.Id).Distinct().Count());
        Assert.Equal("1.0.0.0", outcome.Entries[1].Old.Version);
    }

    /// <summary>A bus driver makes Windows create the devices behind it anew, sometimes only seconds later and under another ID.</summary>
    [Fact]
    public async Task DeviceMadeAnewUnderAnotherId_IsFoundAtTheEnd()
    {
        var bus = Item(Device(1));
        var child = Item(Device(2));
        FakeWindows windows = null!;
        windows = new FakeWindows(bus.Device, child.Device)
        {
            OnInstall = () => windows.Devices.RemoveAll(d => d.InstanceId == child.Device.InstanceId),
            OnWait = () =>
            {
                if (windows.Devices.Count == 1)
                {
                    windows.Devices.Add(child.Device with { InstanceId = child.Device.InstanceId + "&new" });
                }
            },
        };

        var outcome = await Run([bus, child], Downloads(Task.FromResult(Fetched(bus)), Task.FromResult(Fetched(child))), windows);

        Assert.Equal([InstallResult.Installed, InstallResult.Installed], outcome.Entries.Select(e => e.Result));
        Assert.Equal(child.Device.InstanceId + "&new", outcome.Entries[1].DeviceInstanceId);
    }

    /// <summary>Windows says "installed" while the device is still being started again.</summary>
    [Fact]
    public async Task DeviceAwayRightAfterItsInstall_IsWaitedFor()
    {
        var item = Item(Device(1));
        FakeWindows windows = null!;
        Device? away = null;
        windows = new FakeWindows(item.Device)
        {
            OnInstall = () =>
            {
                away = windows.Devices[0];
                windows.Devices.Clear();
            },
            OnWait = () => windows.Devices.Add(away!),
        };

        Assert.Equal(InstallResult.Installed, Assert.Single((await Run([item], Downloads(Task.FromResult(Fetched(item))), windows)).Entries).Result);
    }

    [Fact]
    public async Task DeviceChangedSinceItsPackageWasChecked_IsCheckedAgain()
    {
        var first = Item(Device(1));
        var second = Item(Device(2));
        FakeWindows windows = null!;
        windows = new FakeWindows(first.Device, second.Device)
        {
            OnInstall = () =>
            {
                if (windows.Devices[1].Driver!.Version == "1.0.0.0")
                {
                    windows.Devices[1] = windows.Devices[1] with { Driver = windows.Devices[1].Driver! with { Version = "1.5.0.0" } };
                }
            },
        };

        var outcome = await Run([first, second], Downloads(Task.FromResult(Fetched(first)), Task.FromResult(Fetched(second))), windows);

        Assert.Equal(2, windows.Log.Count(l => l == "prepare Device 2"));
        Assert.Equal("1.5.0.0", outcome.Entries[1].Old.Version);
    }

    private static MoreWork More(bool hasUnchecked, params IReadOnlyList<DeviceUpdateCheck>[] rounds)
    {
        int round = 0;
        return new MoreWork(
            hasUnchecked,
            (_, _, _) => Task.FromResult(round < rounds.Length ? rounds[round++] : []),
            (items, _) => Downloads([.. items.Select(i => Task.FromResult(Fetched(i)))]));
    }

    [Fact]
    public async Task WhatAppearsThroughTheInstalls_GoesInInTheSameRun()
    {
        var chipset = Item(Device(1));
        var found = Item(Device(2));
        var windows = new FakeWindows(chipset.Device, found.Device);
        var events = new Events();

        var outcome = await Run([chipset], Downloads(Task.FromResult(Fetched(chipset))), windows, events: events, more: More(false, [found]));

        Assert.Equal(["install Device 1", "install Device 2"], windows.Installs);
        Assert.Equal(2, outcome.Entries.Count);

        // The second one is empty: the run has looked once more and found nothing.
        Assert.Equal([1, 0], events.All.OfType<MoreFound>().Select(m => m.Items.Count));
        Assert.Equal(1, events.All.OfType<MoreFound>().First().FirstIndex);
        Assert.Equal(1, events.All.OfType<EntryRecorded>().Last().Index);
    }

    /// <summary>A long install runs, and another package fails meanwhile: its row must not look busy until its turn comes.</summary>
    [Fact]
    public async Task WhatDoesNotGoIn_IsSaidAtOnce()
    {
        var (first, lost, refused) = (Item(Device(1)), Item(Device(2)), Item(Device(3)));
        var events = new Events();
        IReadOnlyList<UpdateEvent> duringTheInstall = [];
        var windows = new FakeWindows(first.Device, lost.Device, refused.Device)
        {
            PrepareAnswer = d => d.FriendlyName == "Device 3" ? throw new InvalidOperationException("bad signature") : (new VerifiedPackage("C:\\work\\a.inf", first.Best!, "C:\\work"), null),
            OnInstall = () =>
            {
                Assert.True(SpinWait.SpinUntil(() => { lock (events.All) { return events.All.OfType<NotGoingIn>().Count() == 2; } }, TimeSpan.FromSeconds(10)));
                lock (events.All)
                {
                    duringTheInstall = [.. events.All];
                }
            },
        };

        var outcome = await Run(
            [first, lost, refused],
            Downloads(Task.FromResult(Fetched(first)), Task.FromException<Updater.Fetched>(new IOException("lost")), Task.FromResult(Fetched(refused))),
            windows,
            events: events);

        Assert.Equal([new NotGoingIn(1, "lost"), new NotGoingIn(2, "bad signature")], duringTheInstall.OfType<NotGoingIn>().OrderBy(n => n.Index));
        Assert.Equal(["lost", "bad signature"], outcome.Entries.Skip(1).Select(e => e.Message));
    }

    [Fact]
    public async Task ADeviceThatIsGone_IsWaitedForAloud()
    {
        var item = Item(Device(1));
        var events = new Events();

        await Run([item], Downloads(Task.FromResult(Fetched(item))), new FakeWindows(), events: events);

        Assert.Equal([0], Assert.Single(events.All.OfType<WaitingForDevices>()).Indices);
    }

    [Fact]
    public async Task TheLookForMore_EndsAfterAFewRounds()
    {
        var devices = Enumerable.Range(1, 6).Select(n => Device(n)).ToArray();
        var windows = new FakeWindows(devices);

        await Run([Item(devices[0])], Downloads(Task.FromResult(Fetched(Item(devices[0])))), windows, more: More(false, [.. devices.Skip(1).Select(d => (IReadOnlyList<DeviceUpdateCheck>)[Item(d)])]));

        Assert.Equal(1 + InstallLoop.MaxLooks, windows.Installs.Count);
    }

    /// <summary>Nothing installed, nothing left unchecked: there is nothing to look for, and nobody waits for it.</summary>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task NothingInstalled_LooksOnlyForWhatTheCheckLeftOut(bool hasUnchecked, int looks)
    {
        var item = Item(Device(1));
        var events = new Events();

        await Run([item], Downloads(Task.FromException<Updater.Fetched>(new IOException("no"))), new FakeWindows(item.Device), events: events, more: More(hasUnchecked));

        Assert.Equal(looks, events.All.OfType<LookingForMore>().Count());
    }

    [Fact]
    public async Task TheLookForMoreFails_WhatIsInStaysIn()
    {
        var item = Item(Device(1));
        var more = new MoreWork(false, (_, _, _) => throw new IOException("no internet"), (_, _) => throw new InvalidOperationException());

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), new FakeWindows(item.Device), more: more);

        Assert.Equal(UpdateStop.Completed, outcome.Stop);
        Assert.True(outcome.AllSucceeded);
    }

    private sealed class Card(FakeWindows windows, Task ready, bool willInstall = true, ICardInstall? goesInWith = null, bool otherInTheWay = false) : ICardInstall
    {
        public HistoryEntry? OtherNotInstalled(RestorePointHandle? point) => otherInTheWay ? Entry("other card", InstallResult.KeptCurrent, "no update for it") : null;

        public Task Ready => ready;

        public ICardInstall? GoesInWith => goesInWith;

        public bool WillInstall => willInstall;

        public Task InstallAsync(RestorePointHandle? point, Action<HistoryEntry> record)
        {
            if (willInstall)
            {
                windows.Log.Add($"install card, restore point {point?.SequenceNumber}");
            }

            record(Entry("card", willInstall ? InstallResult.Installed : InstallResult.Failed, null));
            record(Entry("sound of the card", InstallResult.Installed, null));
            return Task.CompletedTask;
        }

        public HistoryEntry NotInstalled(string reason, RestorePointHandle? point) => Entry("card", InstallResult.Failed, reason);

        private static HistoryEntry Entry(string name, InstallResult result, string? message) => new(
            name, DateTimeOffset.UnixEpoch, name, name, name, new HistoryDriver(null, null, null, null), new HistoryDriver(null, null, null, null), null, "maker", result, message, null);
    }

    /// <summary>One click for everything: the card in the same run, before the network driver, with the same restore point.</summary>
    [Fact]
    public async Task GraphicsCard_GoesInWithTheOthers_BeforeTheNetworkDriver()
    {
        var chipset = Item(Device(1));
        var network = Item(Device(2, className: "Net"));
        var windows = new FakeWindows(chipset.Device, network.Device);
        var events = new Events();

        var outcome = await Run(
            [chipset, network], Downloads(Task.FromResult(Fetched(chipset)), Task.FromResult(Fetched(network))), windows, events: events, cards: new Card(windows, Task.Delay(50, TestContext.Current.CancellationToken)));

        Assert.Equal(["install Device 1", "install card, restore point 7", "install Device 2"], windows.Installs);

        // The card's own row comes after the drivers', the row of its part after all the others.
        Assert.Equal(["Device 1", "Device 2", "card", "sound of the card"], outcome.Entries.Select(e => e.DeviceName));
        Assert.Equal([2, 3], events.All.OfType<EntryRecorded>().Where(e => e.Entry.Source == "maker").Select(e => e.Index));
        Assert.Equal(2, Assert.Single(events.All.OfType<CardFinished>()).Index);
        Assert.True(events.All.FindIndex(e => e is CardFinished) > events.All.FindLastIndex(e => e is EntryRecorded { Entry.Source: "maker" }));
    }

    /// <summary>
    /// Its driver went in with the first card's, and the note that names both goes with the next install: a driver that became
    /// ready meanwhile must not come in between.
    /// </summary>
    [Fact]
    public async Task ACardThatGoesInWithAnother_IsRecordedRightAfterIt()
    {
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device);
        var events = new Events();
        var download = new TaskCompletionSource<Updater.Fetched>();
        var first = new Card(windows, Task.CompletedTask);
        var second = new Card(windows, Task.CompletedTask, willInstall: false, goesInWith: first);
        events.On = e =>
        {
            if (e is EntryRecorded { Index: 1 })
            {
                download.TrySetResult(Fetched(item));
            }
        };

        await Run([item], Downloads(download.Task), windows, events: events, cards: [first, second]);

        Assert.Equal([1, 3, 2, 4, 0], events.All.OfType<EntryRecorded>().Select(e => e.Index));
    }

    /// <summary>The screen adds a row for every entry and every driver found, and the numbers of both must fit together.</summary>
    [Fact]
    public async Task WhatIsFoundAfterACard_GetsTheRowsAfterTheCardsParts()
    {
        var found = Item(Device(1));
        var windows = new FakeWindows(found.Device);
        var events = new Events();

        await Run([], Downloads(), windows, events: events, more: More(false, [found]), cards: new Card(windows, Task.CompletedTask));

        Assert.Equal(2, events.All.OfType<MoreFound>().First().FirstIndex);
        Assert.Equal([0, 1, 2], events.All.OfType<EntryRecorded>().Select(e => e.Index));
    }

    [Fact]
    public async Task StoppedBeforeTheCard_ItIsRecordedAsCancelled()
    {
        using var stop = new CancellationTokenSource();
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device) { OnInstall = stop.Cancel };

        var outcome = await Run([item], Downloads(Task.FromResult(Fetched(item))), windows, stop: stop, cards: new Card(windows, new TaskCompletionSource().Task));

        Assert.Equal(UpdateStop.Cancelled, outcome.Stop);
        Assert.Equal(Updater.CancelledReason, outcome.Entries[1].Message);
    }

    /// <summary>The next check must know why the package can't go in, or it offers the same 1 GB download again.</summary>
    [Fact]
    public async Task StoppedBeforeTheCard_TheOtherCardInTheWayIsRecordedToo()
    {
        using var stop = new CancellationTokenSource();
        var item = Item(Device(1));
        var windows = new FakeWindows(item.Device) { OnInstall = stop.Cancel };
        var events = new Events();

        var outcome = await Run(
            [item], Downloads(Task.FromResult(Fetched(item))), windows, stop: stop, events: events, cards: new Card(windows, new TaskCompletionSource().Task, otherInTheWay: true));

        Assert.Equal(["Device 1", "card", "other card"], outcome.Entries.Select(e => e.DeviceName));
        Assert.Equal(InstallResult.KeptCurrent, outcome.Entries[2].Result);
        Assert.Equal([0, 1, 2], events.All.OfType<EntryRecorded>().Select(e => e.Index));
    }

    [Fact]
    public async Task ACardWhosePackageIsRefused_NeedsNoRestorePoint()
    {
        var windows = new FakeWindows();

        var outcome = await Run([], Downloads(), windows, restore: new TaskCompletionSource<RestorePointStep>().Task, cards: new Card(windows, Task.CompletedTask, willInstall: false));

        Assert.Equal(InstallResult.Failed, outcome.Entries[0].Result);
        Assert.Empty(windows.Log);
    }

    /// <summary>Windows installs on the first and leaves the twin alone, because its driver is newer than the package's own number.</summary>
    [Fact]
    public async Task ATwinThatWindowsLeavesAlone_KeptItsDriver()
    {
        var first = Item(Device(1));
        var second = Item(Device(2, version: "1.9.0.0") with { HardwareIds = first.Device.HardwareIds });
        FakeWindows windows = null!;
        windows = new FakeWindows(first.Device, second.Device) { OnInstall = () => windows.Devices[1] = second.Device };

        var outcome = await Run([first, second], Downloads(Task.FromResult(Fetched(first)), Task.FromResult(Fetched(second))), windows);

        Assert.Equal([InstallResult.Installed, InstallResult.KeptCurrent], outcome.Entries.Select(e => e.Result));
        Assert.True(outcome.Entries[1].KeptOldDriver);
    }

    /// <summary>A twin plugged in while the package is checked again must not get the driver without a backup.</summary>
    [Fact]
    public async Task ATwinThatAppearsDuringASecondCheck_StopsTheInstall()
    {
        var item = Item(Device(1));
        int checks = 0;
        FakeWindows windows = null!;
        windows = new FakeWindows(item.Device with { Driver = item.Device.Driver! with { Version = "1.1.0.0" } })
        {
            PrepareAnswer = device =>
            {
                if (++checks == 2)
                {
                    windows.Devices.Add(device with { InstanceId = "TWIN" });
                }

                return (new VerifiedPackage("C:\\work\\a.inf", item.Best!, "C:\\work"), null);
            },
        };

        var entry = Assert.Single((await Run([item], Downloads(Task.FromResult(Fetched(item))), windows)).Entries);

        Assert.Equal(InstallReason.SharedId, InstallReasons.Of(entry));
        Assert.Empty(windows.Installs);
    }
}
