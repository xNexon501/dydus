using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine.Tests;

/// <summary>
/// One install that changes several devices: NVIDIA's setup every NVIDIA card, AMD's display driver every card of one model, and
/// its HDMI audio driver the audio of every AMD card. Each of them needs its backup before it and its history entry after it, or its old driver is gone for good.
/// </summary>
public sealed class CardInstallTests : IDisposable
{
    private const string Old = "32.0.15.6094";
    private const string New = "32.0.16.2147";
    private const string AudioId = @"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01&SUBSYS_00AA0100&REV_1008";

    private static readonly DriverVersion _audioVersion = new(10, 0, 1, 45);
    private static readonly DateOnly _audioDate = new(2026, 11, 1);

    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;
    private readonly HistoryFile _history;
    private readonly List<string> _log = [];
    private readonly List<string> _deleted = [];
    private List<Device> _devices = [];
    private Action? _onWait;

    public CardInstallTests() => _history = HistoryFile.OpenUnchecked(HistoryPath);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string HistoryPath => Path.Combine(_dir, "history.json");

    private string NotePath => Path.Combine(_dir, "installing.json");

    private static readonly GpuDriverOffer _nvidia = new()
    {
        Vendor = GpuVendor.Nvidia,
        Channel = GpuChannel.GameReady,
        Title = "GeForce Game Ready Driver",
        Version = "621.47",
        Date = new DateOnly(2026, 12, 1),
    };

    private static readonly GpuDriverOffer _amd = new()
    {
        Vendor = GpuVendor.Amd,
        Channel = GpuChannel.Recommended,
        Title = "AMD Software",
        Version = "26.12.1",
        Date = new DateOnly(2026, 12, 1),
    };

    private static Device Nvidia(int number, string? version = Old, string inf = "oem12.inf") => new()
    {
        InstanceId = $@"PCI\VEN_10DE&DEV_2684\{number}",
        FriendlyName = $"GeForce {number}",
        ClassName = "Display",
        HardwareIds = [@"PCI\VEN_10DE&DEV_2684&SUBSYS_00000000&REV_A1"],
        Driver = version is null ? null : new InstalledDriver { Version = version, Provider = "NVIDIA", InfPath = inf },
    };

    private static Device Audio(int number, string version = "10.0.1.30", string hardwareId = AudioId) => new()
    {
        InstanceId = $@"HDAUDIO\{number}",
        FriendlyName = $"AMD audio {number}",
        ClassName = "MEDIA",
        HardwareIds = [hardwareId],
        Driver = new InstalledDriver { Version = version, Date = new DateOnly(2025, 1, 1), Provider = "Advanced Micro Devices", InfPath = "oem20.inf" },
    };

    private static DriverOffer AudioOffer() => new(
        new DriverCandidate { Source = "AMD Software", Id = "26.12.1", Title = "AMD Software", Version = _audioVersion, Date = _audioDate, HardwareIds = [AudioId] }, AudioId, 0);

    private CardCalls Calls(Action<string>? onUpdate = null, InstallOutcome outcome = InstallOutcome.Installed, string? backupFails = null) => new(
        () => [.. _devices],
        (device, id) =>
        {
            _log.Add($"backup {device.FriendlyName}");
            return device.FriendlyName == backupFails ? throw new IOException("full") : device.Driver is null ? null : id;
        },
        _deleted.Add,
        (id, _, _) =>
        {
            _log.Add($"install {id}");
            onUpdate?.Invoke(id);
            return new InstallAttempt(outcome, false, outcome == InstallOutcome.Failed ? "no" : null);
        },
        () =>
        {
            _log.Add("wait");
            _onWait?.Invoke();
        },
        device => $"release of {device.FriendlyName}");

    private void Change(int index, string version) => _devices[index] = _devices[index] with { Driver = (_devices[index].Driver ?? new InstalledDriver()) with { Version = version, InfPath = "oem40.inf" } };

    private async Task<NvidiaRun> RunSetup(Action setup, InstallerRun? answer = null, CardCalls? calls = null)
    {
        var run = await NvidiaInstall.RunAsync(
            _devices[0], _nvidia, _history, null,
            () =>
            {
                _log.Add("setup");
                Assert.True(File.Exists(NotePath));
                setup();
                return Task.FromResult(answer ?? new InstallerRun(0, TimeSpan.FromMinutes(1)));
            },
            calls ?? Calls(), null);
        Record(run.Others.Prepend(run.Card));
        Assert.All(run.Others.Prepend(run.Card), e => Assert.Equal("NVIDIA Corporation", e.Signer));
        return run;
    }

    /// <summary>The note of the install goes with its last entry, also when a card got none.</summary>
    private void Record(IEnumerable<HistoryEntry> entries)
    {
        foreach (var entry in entries)
        {
            _history.Add(entry);
        }

        Assert.False(File.Exists(NotePath));
    }

    [Fact]
    public async Task Setup_EveryNvidiaCardIsBackedUpFirst_AndEachChangedOneGetsItsEntry()
    {
        _devices = [Nvidia(1), Nvidia(2, "32.0.15.5000", "oem13.inf")];

        var run = await RunSetup(() =>
        {
            Change(0, New);
            Change(1, New);
        });

        Assert.Equal(["backup GeForce 1", "backup GeForce 2", "setup"], _log);
        var other = Assert.Single(run.Others);
        Assert.All([run.Card, other], e => Assert.Equal((InstallResult.Installed, New), (e.Result, e.New.Version)));
        Assert.Equal((Old, "32.0.15.5000"), (run.Card.Old.Version, other.Old.Version));
        Assert.Equal((run.Card.Id, other.Id), (run.Card.BackupFolder, other.BackupFolder));
        Assert.NotEqual(run.Card.Id, other.Id);
        Assert.Empty(_deleted);
    }

    /// <summary>The package has 1 to 2 GB; both ways back work from one copy.</summary>
    [Fact]
    public async Task Setup_CardsWithTheSamePackage_ShareOneBackup()
    {
        _devices = [Nvidia(1), Nvidia(2)];

        var run = await RunSetup(() =>
        {
            Change(0, New);
            Change(1, New);
        });

        Assert.Equal(["backup GeForce 1", "setup"], _log);
        Assert.Equal(run.Card.BackupFolder, Assert.Single(run.Others).BackupFolder);
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Setup_ACardItLeftAlone_NoEntryAndNoBackupLeft()
    {
        _devices = [Nvidia(1), Nvidia(2, inf: "oem13.inf")];

        var run = await RunSetup(() => Change(0, New));

        Assert.Empty(run.Others);
        Assert.Equal(Assert.Single(_deleted), run.Card.Id[..^1] + "2");
    }

    [Fact]
    public async Task Setup_ACardLeftAlone_ButItsBackupIsTheOneTheOtherNeeds_ItStays()
    {
        _devices = [Nvidia(1), Nvidia(2)];

        var run = await RunSetup(() => Change(0, New));

        Assert.Empty(run.Others);
        Assert.Empty(_deleted);
    }

    /// <summary>Nothing shows yet which cards get the driver at the restart, so each one keeps its way back.</summary>
    [Fact]
    public async Task Setup_RestartNeededAndNothingChangedYet_AllCardsWait()
    {
        _devices = [Nvidia(1), Nvidia(2)];

        var run = await RunSetup(() => { }, new InstallerRun(1, TimeSpan.Zero));

        Assert.All([run.Card, Assert.Single(run.Others)], e => Assert.Equal((InstallResult.RebootRequired, null), (e.Result, e.New.Version)));
    }

    /// <summary>Windows makes the card anew after its driver was replaced; a look at that moment must not cost it its way back.</summary>
    [Fact]
    public async Task Setup_ACardIsAwayForAMoment_IsLookedForAgain()
    {
        _devices = [Nvidia(1), Nvidia(2, inf: "oem13.inf")];
        var away = _devices[1] with { Driver = new InstalledDriver { Version = New, Provider = "NVIDIA", InfPath = "oem40.inf" } };
        _onWait = () => _devices.Add(away);

        var run = await RunSetup(() =>
        {
            Change(0, New);
            _devices.RemoveAt(1);
        });

        Assert.Equal((InstallResult.Installed, New), (Assert.Single(run.Others).Result, run.Others[0].New.Version));
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Setup_ACardStaysAway_KeepsItsBackupAndGetsAnEntry()
    {
        _devices = [Nvidia(1), Nvidia(2, inf: "oem13.inf")];

        var run = await RunSetup(() =>
        {
            Change(0, New);
            _devices.RemoveAt(1);
        });

        var other = Assert.Single(run.Others);
        Assert.Equal((InstallResult.RebootRequired, null, other.Id), (other.Result, other.New.Version, other.BackupFolder));
        Assert.Empty(_deleted);
    }

    /// <summary>It is refused before the setup; if one still slips through, the change can be rolled back.</summary>
    [Fact]
    public async Task Setup_ACardGotALowerVersion_IsRecordedAsChanged()
    {
        _devices = [Nvidia(1), Nvidia(2, "32.0.16.9999")];

        var run = await RunSetup(() =>
        {
            Change(0, New);
            Change(1, New);
        });

        Assert.Equal((InstallResult.Installed, New), (Assert.Single(run.Others).Result, run.Others[0].New.Version));
    }

    [Theory]
    [InlineData("32.0.15.6094", "NVIDIA", true)]
    [InlineData("32.0.16.2147", "NVIDIA", true)]
    [InlineData(null, "", true)]
    [InlineData("32.0.16.2550", "NVIDIA", false)]
    [InlineData("32.0.15.6094", "Contoso", false)]
    public void OtherCardProblem_ANewerDriverOrAMakersOwn_StaysOnTheOtherCard(string? version, string provider, bool runs)
    {
        var other = Nvidia(2, version);
        other = version is null ? other : other with { Driver = other.Driver! with { Provider = provider } };

        Assert.Equal(runs, NvidiaInstall.OtherCardProblem(_nvidia, [other.InstanceId], [Nvidia(1), other]) is null);
        Assert.Null(NvidiaInstall.OtherCardProblem(_nvidia, [], [Nvidia(1), other]));
    }

    /// <summary>The setup took the old driver away and then failed: Windows' own driver is no success, whatever its number.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(0)]
    public async Task Setup_LeftTheCardOnWindowsOwnDriver_IsAFailure(int exitCode)
    {
        _devices = [Nvidia(1), Nvidia(2)];

        var run = await RunSetup(
            () => _devices = [.. _devices.Select(d => d with { Driver = new InstalledDriver { Version = "10.0.26100.1", Provider = "Microsoft", InfPath = "display.inf" } })],
            new InstallerRun(exitCode, TimeSpan.Zero));

        Assert.All([run.Card, Assert.Single(run.Others)], e =>
        {
            Assert.Equal(InstallResult.Failed, e.Result);
            Assert.Equal(run.Card.Id, e.BackupFolder);
        });
    }

    [Fact]
    public async Task Setup_RestartNeededButTheCardHasTheDriver_TheUnchangedOneWasLeftAlone()
    {
        _devices = [Nvidia(1), Nvidia(2)];

        var run = await RunSetup(() => Change(0, New), new InstallerRun(1, TimeSpan.Zero));

        Assert.Equal(InstallResult.RebootRequired, run.Card.Result);
        Assert.Empty(run.Others);
    }

    [Fact]
    public async Task Setup_StillRunsAtTheLimit_EveryCardKeepsItsBackupAndItsEntry()
    {
        _devices = [Nvidia(1), Nvidia(2, inf: "oem13.inf")];

        var run = await RunSetup(() => { }, new InstallerRun(null, TimeSpan.FromHours(1)));

        Assert.True(run.TimedOut);
        Assert.All([run.Card, Assert.Single(run.Others)], e =>
        {
            Assert.Equal((InstallResult.Failed, GpuUpdater.TimedOutReason), (e.Result, e.Message));
            Assert.Equal(e.Id, e.BackupFolder);
        });
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Setup_FailedAndChangedNothing_OnlyTheCardSaysSo()
    {
        _devices = [Nvidia(1), Nvidia(2)];

        var run = await RunSetup(() => { }, new InstallerRun(5, TimeSpan.Zero));

        Assert.Equal((InstallResult.Failed, "the NVIDIA installer ended with code 5"), (run.Card.Result, run.Card.Message));
        Assert.Empty(run.Others);
    }

    [Fact]
    public async Task Setup_CouldNotBeRun_EveryCardKeepsItsWayBack()
    {
        _devices = [Nvidia(1), Nvidia(2)];

        var run = await RunSetup(() => throw new InvalidOperationException("blocked"));

        Assert.All([run.Card, Assert.Single(run.Others)], e => Assert.Equal("the installer could not be run: blocked", e.Message));
    }

    [Fact]
    public async Task Setup_TheSecondBackupFails_NothingRunsAndTheFirstBackupGoes()
    {
        _devices = [Nvidia(1), Nvidia(2, inf: "oem13.inf")];

        var run = await RunSetup(() => { }, calls: Calls(backupFails: "GeForce 2"));

        Assert.Equal(["backup GeForce 1", "backup GeForce 2"], _log);
        Assert.Equal((InstallResult.Failed, null, "backup failed, not installed: full"), (run.Card.Result, run.Card.BackupFolder, run.Card.Message));
        Assert.Empty(run.Others);
        Assert.Equal([run.Card.Id], _deleted);
    }

    /// <summary>DYDUŚ was ended in the middle: at the next start both cards are in the history, with their backups.</summary>
    [Fact]
    public async Task Setup_CutOff_TheNoteHasEveryCard()
    {
        _devices = [Nvidia(1), Nvidia(2)];
        string copy = Path.Combine(_dir, "cut");
        Directory.CreateDirectory(copy);
        await RunSetup(() =>
        {
            // The note is held open for writing here.
            using var note = new FileStream(NotePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var to = File.Create(Path.Combine(copy, "installing.json"));
            note.CopyTo(to);
        });

        var found = HistoryFile.OpenUnchecked(Path.Combine(copy, "history.json"), () => [Nvidia(1, New), Nvidia(2, New)]).Current.Entries;

        Assert.Equal(["GeForce 1", "GeForce 2"], found.Select(e => e.DeviceName));
        Assert.All(found, e => Assert.Equal((InstallResult.Installed, New), (e.Result, e.New.Version)));
        Assert.All(found, e => Assert.NotNull(e.BackupFolder));
    }

    private AmdTarget Target(params Device[] together) => new(_devices[0], new VerifiedPackage(@"C:\work\audio.inf", AudioOffer(), @"C:\work")) { Together = together };

    [Fact]
    public void AmdAudio_OneInstall_EveryDeviceBackedUpFirst_AndAnEntryForEach()
    {
        _devices = [Audio(1), Audio(2)];

        var entries = AmdDriverInstall.InstallOn(Target(_devices[1]), _amd, _history, null, Calls(_ =>
        {
            Assert.True(File.Exists(NotePath));
            Change(0, "10.0.1.45");
            Change(1, "10.0.1.45");
        }), null);

        // One package, one copy.
        Assert.Equal(["backup AMD audio 1", $"install {AudioId}"], _log);
        Assert.Equal(["AMD audio 1", "AMD audio 2"], entries.Select(e => e.DeviceName));
        Assert.All(entries, e => Assert.Equal((InstallResult.Installed, "10.0.1.30", "10.0.1.45", entries[0].Id), (e.Result, e.Old.Version, e.New.Version, e.BackupFolder)));
        Assert.Equal(2, entries.Select(e => e.Id).Distinct().Count());
        Record(entries);
    }

    [Fact]
    public void AmdAudio_WindowsKeepsTheOtherOnesDriver_NotAFailure()
    {
        _devices = [Audio(1), Audio(2)];

        var entries = AmdDriverInstall.InstallOn(Target(_devices[1]), _amd, _history, null, Calls(_ => Change(0, "10.0.1.45")), null);

        Assert.Equal([InstallResult.Installed, InstallResult.KeptCurrent], entries.Select(e => e.Result));
        Record(entries);
    }

    [Fact]
    public void AmdAudio_BackupFails_NothingIsInstalledOnAnyOfThem()
    {
        _devices = [Audio(1), Audio(2) with { Driver = Audio(2).Driver! with { InfPath = "oem21.inf" } }];

        var entries = AmdDriverInstall.InstallOn(Target(_devices[1]), _amd, _history, null, Calls(backupFails: "AMD audio 2"), null);

        Assert.DoesNotContain(_log, l => l.StartsWith("install", StringComparison.Ordinal));
        Assert.All(entries, e => Assert.Equal((InstallResult.Failed, null), (e.Result, e.BackupFolder)));
        Assert.Equal([entries[0].Id], _deleted);
    }

    [Fact]
    public void Together_TheAudioOfTheOtherAmdCards()
    {
        _devices = [Audio(1), Audio(2), Audio(3, hardwareId: @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897")];

        Assert.Equal([_devices[1]], AmdDriverInstall.Together(_devices[0], AudioOffer(), _devices, _devices, _ => AudioId, "HDMI audio driver"));
    }

    /// <summary>A device with the ID that is not on an AMD card in this PC, for example one in a dock.</summary>
    [Fact]
    public void Together_AnotherDeviceHasTheId_Refused()
    {
        _devices = [Audio(1), Audio(2)];

        var ex = Assert.Throws<PackageVerificationException>(() => AmdDriverInstall.Together(_devices[0], AudioOffer(), _devices, [_devices[0]], _ => AudioId, "HDMI audio driver"));

        Assert.Contains("1 other device(s) share the ID", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>It has a newer driver: Windows could still put this one on it, because it looks at the date first.</summary>
    [Fact]
    public void Together_NoUpdateForTheOther_Refused()
    {
        _devices = [Audio(1), Audio(2, "10.0.1.99")];

        Assert.Throws<PackageVerificationException>(() => AmdDriverInstall.Together(_devices[0], AudioOffer(), _devices, _devices, _ => null, "HDMI audio driver"));
    }

    [Fact]
    public void Together_TheOtherHasTheDriverAlready_IsLeftOut()
    {
        var has = Audio(2) with { Driver = new InstalledDriver { Version = _audioVersion.ToString(), Date = _audioDate, InfPath = "oem20.inf" } };
        _devices = [Audio(1), has];

        Assert.Empty(AmdDriverInstall.Together(_devices[0], AudioOffer(), _devices, _devices, _ => null, "HDMI audio driver"));
    }

    /// <summary>A Radeon and a processor with AMD graphics: two cards, each with its own HDMI audio, all under the same ID.</summary>
    private static List<Device> TwoAmdCards(string audioVersion = "10.0.1.30")
    {
        static Device Function(int bus, int function, string className, string id) => new()
        {
            InstanceId = $@"PCI\{id}\{bus}",
            ClassName = className,
            HardwareIds = [$@"PCI\{id}&SUBSYS_00000000&REV_C1"],
            ParentInstanceId = $"bridge {bus}",
            Address = (uint)function,
            Driver = new InstalledDriver { Version = "32.0.1.1", Provider = "Advanced Micro Devices, Inc." },
        };

        var devices = new List<Device>();
        for (int bus = 1; bus <= 2; bus++)
        {
            var controller = Function(bus, 1, "System", "VEN_1002&DEV_AB28");
            devices.AddRange([Function(bus, 0, "Display", $"VEN_1002&DEV_73B{bus}"), controller, Audio(bus, audioVersion) with { ParentInstanceId = controller.InstanceId, Enumerator = "HDAUDIO" }]);
        }

        return devices;
    }

    private static AmdPlan Plan(List<Device> devices) => new(
        new AmdTarget(devices[0], new VerifiedPackage(@"C:\work\u.inf", new DriverOffer(AudioOffer().Candidate, devices[0].HardwareIds[0], 0), @"C:\work")),
        [new AmdTarget(devices[2], new VerifiedPackage(@"C:\work\audio.inf", AudioOffer(), @"C:\work")) { Together = [devices[5]] }],
        []);

    [Fact]
    public void Refresh_BothAudioDevicesStillThere_StayTogether()
    {
        var devices = TwoAmdCards();

        var plan = AmdDriverInstall.Refresh(Plan(devices), devices, null);

        Assert.Equal([devices[5]], Assert.Single(plan.Audio).Together);
    }

    /// <summary>The other card went in first in the same run and brought it for both.</summary>
    [Fact]
    public void Refresh_TheAudioDriverIsThereAlready_IsNotInstalledAgain()
    {
        var devices = TwoAmdCards();
        var now = devices.ConvertAll(d => d.ClassName == "MEDIA" ? d with { Driver = d.Driver! with { Version = _audioVersion.ToString(), Date = _audioDate } } : d);

        Assert.Empty(AmdDriverInstall.Refresh(Plan(devices), now, null).Audio);
    }

    private const string ModelId = @"PCI\VEN_1002&DEV_73BF&REV_C1";
    private const string BoardId = @"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C1";

    private static readonly DriverVersion _displayVersion = new(32, 0, 21046, 1001);

    private static Device Radeon(int number, string version = "32.0.21025.1024", string board = "0E3A1002") => new()
    {
        InstanceId = $@"PCI\VEN_1002&DEV_73BF\{number}",
        FriendlyName = $"Radeon {number}",
        ClassName = "Display",
        HardwareIds = [$@"PCI\VEN_1002&DEV_73BF&SUBSYS_{board}&REV_C1", @"PCI\VEN_1002&DEV_73BF&SUBSYS_" + board, ModelId, @"PCI\VEN_1002&DEV_73BF"],
        Driver = new InstalledDriver { Version = version, Date = new DateOnly(2026, 8, 1), Provider = "Advanced Micro Devices, Inc.", InfPath = "oem12.inf" },
    };

    private static DriverOffer DisplayOffer(string matchedId = ModelId) => new(
        new DriverCandidate { Source = "AMD Software", Id = "26.12.1", Title = "AMD Software", Version = _displayVersion, Date = new DateOnly(2026, 12, 1), HardwareIds = [ModelId, BoardId] }, matchedId, 0);

    /// <summary>AMD's INF names some older models by the device alone, so Windows puts the driver on every revision.</summary>
    [Fact]
    public void AnotherRevision_InTheWayOnlyWhenThePackageNamesTheModelWithoutOne()
    {
        const string DeviceOnly = @"PCI\VEN_1002&DEV_73BF";
        var own = Radeon(1);
        var other = Radeon(2) with { HardwareIds = [@"PCI\VEN_1002&DEV_73BF&SUBSYS_0E3A1002&REV_C3", @"PCI\VEN_1002&DEV_73BF&REV_C3", DeviceOnly] };

        Assert.NotNull(AmdDriverInstall.OtherRevisionProblem(own, DisplayOffer(DeviceOnly), [own, other]));
        Assert.Null(AmdDriverInstall.OtherRevisionProblem(own, DisplayOffer(), [own, other]));

        // A twin is asked about before, and goes in together with it.
        Assert.Null(AmdDriverInstall.OtherRevisionProblem(own, DisplayOffer(DeviceOnly), [own, Radeon(2)]));
        Assert.Null(AmdDriverInstall.OtherRevisionProblem(own, DisplayOffer(DeviceOnly), [own]));
    }

    /// <summary>Two cards of one model and the audio devices of both.</summary>
    private AmdPlan Twins(params LeftOutPart[] leftOut) => new(
        new AmdTarget(_devices[0], new VerifiedPackage(@"C:\work\u.inf", DisplayOffer(), @"C:\work")) { Together = [_devices[1]] },
        [new AmdTarget(_devices[2], new VerifiedPackage(@"C:\work\audio.inf", AudioOffer(), @"C:\work")) { Together = [_devices[3]] }],
        leftOut);

    private GpuOptionCalls Parts() => new(
        () => [.. _devices],
        (_, _, _) => null,
        (_, _, _, _) => throw new InvalidOperationException(),
        _ => throw new InvalidOperationException(),
        _ => null,
        (folder, _) => _log.Add($"save {Path.GetFileName(folder)}"),
        (part, _) =>
        {
            _log.Add($"remove {part.InfName}");
            return false;
        },
        (_, _) => throw new InvalidOperationException());

    private List<HistoryEntry> InstallTwins(CardCalls calls, params LeftOutPart[] leftOut)
    {
        var entries = new List<HistoryEntry>();
        AmdDriverInstall.Install(Twins(leftOut), _amd, _history, null, calls, Parts(), null, e =>
        {
            entries.Add(e);
            _history.Add(e);
        });
        return entries;
    }

    /// <summary>One call for both cards, one for the audio of both; each card has its way back. A part is there once for the whole PC.</summary>
    [Fact]
    public void AmdTwins_OneInstall_ABackupAndAnEntryForEach_AndTheLeftOutPartGoesOnce()
    {
        _devices = [Radeon(1), Radeon(2), Audio(1), Audio(2)];

        var entries = InstallTwins(
            Calls(id =>
            {
                Assert.True(File.Exists(NotePath));
                (int first, string version) = id == ModelId ? (0, _displayVersion.ToString()) : (2, "10.0.1.45");
                Change(first, version);
                Change(first + 1, version);
            }),
            new LeftOutPart(AmdPart.Of(GpuOption.CrashDefenderOff)!, Path.Combine("work-left-out", "amdfendr", "amdfendr.inf")));

        Assert.Equal(["backup Radeon 1", $"install {ModelId}", "backup AMD audio 1", $"install {AudioId}", "save amdfendr", "remove amdfendr.inf"], _log);
        Assert.Equal(["Radeon 1", "Radeon 2", "AMD audio 1", "AMD audio 2", "Radeon 1"], entries.Select(e => e.DeviceName));
        Assert.All(entries, e => Assert.Equal(InstallResult.Installed, e.Result));
        Assert.All(entries.Take(2), e => Assert.Equal(("32.0.21025.1024", "26.12.1", entries[0].Id), (e.Old.Version, e.New.Release, e.BackupFolder)));
        Assert.Equal(["release of Radeon 1", "release of Radeon 2"], entries.Take(2).Select(e => e.Old.Release));
        Assert.Equal(5, entries.Select(e => e.Id).Distinct().Count());
        Assert.False(File.Exists(NotePath));
    }

    [Fact]
    public void AmdTwins_TheBackupOfOneFails_NothingGoesOntoEither()
    {
        _devices = [Radeon(1), Radeon(2) with { Driver = Radeon(2).Driver! with { InfPath = "oem13.inf" } }, Audio(1), Audio(2)];

        var entries = InstallTwins(Calls(backupFails: "Radeon 2"));

        Assert.DoesNotContain(_log, l => l.StartsWith("install", StringComparison.Ordinal));
        Assert.All(entries, e => Assert.Equal(InstallResult.Failed, e.Result));
        Assert.Equal([entries[0].Id], _deleted);
    }

    /// <summary>Windows kept the driver of the card the run was started for, but the other one has the new one: its audio goes in as well.</summary>
    [Fact]
    public void AmdTwins_OnlyTheOtherOneChanged_TheRestStillGoesIn()
    {
        _devices = [Radeon(1), Radeon(2), Audio(1), Audio(2)];

        var entries = InstallTwins(Calls(id => Change(id == ModelId ? 1 : 2, id == ModelId ? _displayVersion.ToString() : "10.0.1.45")));

        Assert.Equal([InstallResult.Failed, InstallResult.Installed, InstallResult.Installed, InstallResult.KeptCurrent], entries.Select(e => e.Result));
        Assert.Contains($"install {AudioId}", _log);
    }

    [Fact]
    public void Refresh_AmdTwins_StayTogether_AndOneThatHasTheDriverByNowIsLeftOut()
    {
        _devices = [Radeon(1), Radeon(2), Audio(1), Audio(2)];
        var plan = Twins();

        Assert.Equal([_devices[1]], AmdDriverInstall.Refresh(plan, _devices, null).Display.Together);

        _devices[1] = _devices[1] with { Driver = _devices[1].Driver! with { Version = _displayVersion.ToString(), Date = new DateOnly(2026, 12, 1) } };
        Assert.Empty(AmdDriverInstall.Refresh(plan, _devices, null).Display.Together);
    }

    /// <summary>A card plugged in after the question (a graphics dock): nobody was asked about it.</summary>
    [Fact]
    public void Refresh_AThirdCardOfTheModel_NothingGoesIn()
    {
        _devices = [Radeon(1), Radeon(2), Audio(1), Audio(2)];
        var plan = Twins();
        _devices.Add(Radeon(3));

        var ex = Assert.Throws<PackageVerificationException>(() => AmdDriverInstall.Refresh(plan, _devices, null));

        Assert.StartsWith("display driver: 1 other device(s) share the ID", ex.Message, StringComparison.Ordinal);
    }

    private static readonly PackageInf _inf = PackageInf.Read("u.inf", DriverInf.FromFile(InfFile.Parse("[Version]\r\nSignature=\"$WINDOWS NT$\"\r\n")), new TargetPlatform("amd64", 10, 0, 26300));

    /// <summary>The INF names one board by its own ID: installed with that, Windows would leave the other card out.</summary>
    [Fact]
    public void ForAll_TakesAnIdThatBothCardsHave()
    {
        var (own, other) = (new PackageChoice(_inf, DisplayOffer(BoardId)), new PackageChoice(_inf, DisplayOffer()));
        var (board, plain) = (Radeon(1, board: "52011849"), Radeon(2));

        Assert.Equal(ModelId, AmdDriverInstall.ForAll(board, own, [(plain, other)]).Offer.MatchedId);
        Assert.Equal(ModelId, AmdDriverInstall.ForAll(plain, other, [(board, own)]).Offer.MatchedId);
        Assert.Equal(BoardId, AmdDriverInstall.ForAll(board, own, []).Offer.MatchedId);
    }

    [Fact]
    public void ForAll_TwoDriversOfTheirOwn_Refused()
    {
        var own = new PackageChoice(_inf, DisplayOffer());

        Assert.Throws<PackageVerificationException>(() => AmdDriverInstall.ForAll(Radeon(1), own, [(Radeon(2), new PackageChoice(_inf with { RelativePath = "v.inf" }, DisplayOffer()))]));
        Assert.Throws<PackageVerificationException>(() => AmdDriverInstall.ForAll(Radeon(1, board: "52011849"), new PackageChoice(_inf, DisplayOffer(BoardId)), [(Radeon(2), new PackageChoice(_inf, DisplayOffer(@"PCI\VEN_1002&DEV_73BF&SUBSYS_0E3A1002&REV_C1")))]));
    }

    /// <summary>The other card got a newer driver after the check.</summary>
    [Theory]
    [InlineData("25.10.45.29-261112a", true)]
    [InlineData("25.10.45.31-261201a", true)]
    [InlineData("25.10.46.01-261205a", false)]
    [InlineData(null, false)]
    public void OtherCardProblem_AnAmdTwinWithANewerDriver_StopsTheInstall(string? release, bool runs)
    {
        var offer = _amd with { InternalBuild = "25.10.45.31-261201a" };
        var twin = Radeon(2);

        Assert.Equal(runs, AmdDriverInstall.OtherCardProblem(offer, [twin.InstanceId], [Radeon(1), twin], _ => release) is null);
        Assert.Null(AmdDriverInstall.OtherCardProblem(offer, [], [Radeon(1), twin], _ => release));
    }

    [Fact]
    public void Refresh_ANewDeviceWithTheIdThatWasNotChecked_TheAudioStaysAsItIs()
    {
        var devices = TwoAmdCards();
        var plan = Plan(devices);
        plan = plan with { Audio = [plan.Audio[0] with { Together = [] }] };

        Assert.Empty(AmdDriverInstall.Refresh(plan, devices, null).Audio);
    }
}
