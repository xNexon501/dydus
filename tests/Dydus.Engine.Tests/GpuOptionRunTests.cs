using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Logging;
using Dydus.Core.Settings;
using Dydus.Windows;

namespace Dydus.Engine.Tests;

/// <summary>What the advanced options of a graphics card change, what the history says about it, and what an undo puts back.</summary>
public sealed class GpuOptionRunTests : IDisposable
{
    private const string CardId = @"PCI\VEN_1002&DEV_73BF\6&1&0";
    private const string AudioId = @"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01\7&1";

    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;
    private HistoryFile _history;

    /// <summary>The made-up registry: "device|value".</summary>
    private readonly Dictionary<string, uint> _values = [];
    private readonly List<string> _calls = [];
    private readonly List<HistoryEntry> _recorded = [];
    private readonly List<UpdateEvent> _events = [];
    private List<Device> _devices;
    private DeviceActionResult _restart = new(true, false, null);
    private Func<string, bool> _ignoresWrite = _ => false;
    private Func<AmdPart, bool> _remove = _ => false;
    private bool _addNeedsRestart;
    private bool _physX;
    private string? _physXError;
    private bool _bugReportTool;
    private string? _bugReportToolError;
    private AmdAppState _app;
    private bool _appNeedsRestart;
    private string? _appError;

    /// <summary>The made-up driver store: the folders of AMD's parts.</summary>
    private readonly Dictionary<GpuOption, string> _parts = [];
    private string? _saveError;
    private Func<AmdPart, string?>? _find;

    /// <summary>The made-up start types of services.</summary>
    private readonly Dictionary<string, int> _services = [];

    public GpuOptionRunTests()
    {
        _history = HistoryFile.OpenUnchecked(Path.Combine(_dir, "history.json"));
        _devices =
        [
            new() { InstanceId = CardId, FriendlyName = "AMD Radeon RX 6800 XT", ClassName = "Display", ParentInstanceId = "PCI\\BUS", Address = 0, HardwareIds = [@"PCI\VEN_1002&DEV_73BF"] },
            new() { InstanceId = @"PCI\VEN_1002&DEV_AB28\6&1&1", ClassName = "System", ParentInstanceId = "PCI\\BUS", Address = 1, HardwareIds = [@"PCI\VEN_1002&DEV_AB28"] },
            new() { InstanceId = AudioId, FriendlyName = "AMD High Definition Audio Device", ClassName = "MEDIA", ParentInstanceId = @"PCI\VEN_1002&DEV_AB28\6&1&1", HardwareIds = [@"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01"] },
        ];
        ResetAudio();

        // WHY all three: a part whose package is gone counts as disabled, so a PC as AMD ships it has all of them.
        AllPartsInstalled();
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>What AMD's INF writes when the audio driver is installed.</summary>
    private void ResetAudio() => (_values[$"{AudioId}|ConservationIdleTime"], _values[$"{AudioId}|PerformanceIdleTime"]) = (10, 10);

    private static string Key(GpuSetting s, GpuSettingValue v, Device d) => s.Place == GpuSettingPlace.Machine ? $"PC|{v.Name}" : $"{d.InstanceId}|{v.Name}";

    /// <summary>Whether an entry made now would get this ID. WHY some seconds back too: the ID has the second in it, and the clock goes on.</summary>
    private bool IsNewId(string id) => Enumerable.Range(0, 30).Any(s => _history.Current.NewId(DateTimeOffset.Now.AddSeconds(-s)) == id);

    private GpuOptionCalls Calls() => new(
        () => _devices,
        (s, v, d) => _values.TryGetValue(Key(s, v, d), out uint value) ? value : null,
        (s, v, d, data) =>
        {
            string key = Key(s, v, d);
            if (_ignoresWrite(key))
            {
                return;
            }

            _calls.Add($"{key}={data?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "deleted"}");
            if (data is { } number)
            {
                _values[key] = number;
            }
            else
            {
                _values.Remove(key);
            }
        },
        id =>
        {
            _calls.Add($"restart {id}");
            return _restart;
        },
        part => _find is null ? _parts.GetValueOrDefault(part.Option) : _find(part),
        (folder, id) =>
        {
            if (_saveError is not null)
            {
                throw new IOException(_saveError);
            }

            _calls.Add($"save {Path.GetFileName(folder)} {IsNewId(id)}");
        },
        (part, backup) =>
        {
            Assert.True(IsNewId(backup), backup);
            _calls.Add($"remove {part.InfName}");
            bool restart = _remove(part);
            _parts.Remove(part.Option);
            return restart;
        },
        (part, backup) =>
        {
            _calls.Add($"add {part.InfName} from {backup}");
            return _addNeedsRestart;
        },
        name => _services.TryGetValue(name, out int start) ? start : null,
        (s, v, d) => _maker(s, v, d),
        (part, folder) =>
        {
            _calls.Add($"service {part.Service} from {Path.GetFileName(folder)}");
            _services[part.Service!] = 2;
            return false;
        },
        (part, backup) => _calls.Add($"autostart {part.InfName} from {backup}"),
        () => _physX,
        () =>
        {
            _calls.Add("uninstall PhysX");
            _physX = false;
            return _physXError is null ? false : throw new IOException(_physXError);
        },
        () => _bugReportTool,
        backup =>
        {
            _calls.Add($"take report tool to {backup}");
            _bugReportTool = _bugReportToolError is null ? false : throw new IOException(_bugReportToolError);
        },
        backup =>
        {
            _calls.Add($"report tool from {backup}");
            _bugReportTool = true;
        },
        AppState: () => _app,
        RemoveApp: () =>
        {
            _calls.Add("uninstall app");
            if (_appError is not null || _app == AmdAppState.MakersSetup)
            {
                throw new IOException(_appError ?? "AMD's own setup");
            }

            _app = AmdAppState.None;
            return _appNeedsRestart;
        },
        KeepAutostart: (part, from, to) => _calls.Add($"keep autostart of {from} {IsNewId(to)}"));

    /// <summary>The made-up maker's values: AMD's audio INF writes 10 s, a PC-wide value has none, Ansel is on.</summary>
    private Func<GpuSetting, GpuSettingValue, Device, uint?> _maker = (s, _, _) => s.Place switch
    {
        GpuSettingPlace.AudioDriver => 10,
        GpuSettingPlace.NvidiaTool => 1,
        _ => null,
    };

    private void Apply(params GpuOption[] chosen) => Apply(restartPending: false, GpuVendor.Amd, chosen);

    private void Apply(bool restartPending, GpuVendor vendor, params GpuOption[] chosen)
    {
        _recorded.Clear();
        _events.Clear();
        _calls.Clear();
        var card = vendor == GpuVendor.Amd ? _devices[0] : _devices[0] with { HardwareIds = [@"PCI\VEN_10DE&DEV_2786"] };
        if (vendor == GpuVendor.Nvidia)
        {
            _devices = [card];
        }

        GpuOptionRun.ApplySettings(GpuDevices.From(card)!, chosen, "Driver 1", restartPending, _history, new RestorePointHandle(7, true), Calls(), new Updater.InlineProgress<UpdateEvent>(_events.Add), Record);
    }

    private void Record(HistoryEntry entry)
    {
        _history.Add(entry);
        _recorded.Add(_history.Current.Entries[^1]);
    }

    [Fact]
    public void NothingChosen_NothingTouched()
    {
        Apply();

        Assert.Empty(_calls);
        Assert.Empty(_recorded);
        Assert.Empty(_events);
    }

    [Fact]
    public void AudioSleep_ValuesWritten_DeviceRestarted_OldValuesKept()
    {
        Apply(GpuOption.AudioSleepOff);

        Assert.Equal([$"{AudioId}|ConservationIdleTime=0", $"{AudioId}|PerformanceIdleTime=0", $"restart {AudioId}"], _calls);
        var entry = Assert.Single(_recorded);
        Assert.Equal((InstallResult.Installed, AudioId, "AudioSleepOff", 7L), (entry.Result, entry.DeviceInstanceId, entry.Option!.Option, entry.RestorePoint));
        Assert.Equal([new("ConservationIdleTime", 10, 0), new("PerformanceIdleTime", 10, 0)], entry.Option.Values);
    }

    [Fact]
    public void AudioDevice_ThatCantBeRestarted_AsksForWindowsRestart()
    {
        _restart = new(true, true, null);
        Apply(GpuOption.AudioSleepOff);
        Assert.Equal((InstallResult.RebootRequired, Updater.RestartReason), (_recorded[0].Result, _recorded[0].Message));
    }

    [Fact]
    public void RestartPending_DeviceIsLeftAlone()
    {
        Apply(restartPending: true, GpuVendor.Amd, GpuOption.AudioSleepOff);
        Assert.DoesNotContain(_calls, c => c.StartsWith("restart", StringComparison.Ordinal));
        Assert.Equal(InstallResult.RebootRequired, _recorded[0].Result);
    }

    [Fact]
    public void AlreadySet_NoEntry_SoTheUsersOwnTweakIsNeverUndone()
    {
        _values["PC|OverlayTestMode"] = 5;

        Apply(GpuOption.OverlaysOff);
        Assert.Empty(_recorded);
        Assert.Equal(new GpuOptionNote(GpuOption.OverlaysOff, "already set"), Assert.Single(_events));

        Apply();
        Assert.Empty(_calls);
        Assert.Equal(5u, _values["PC|OverlayTestMode"]);
    }

    [Fact]
    public void Unticked_OwnChangeIsTakenBack()
    {
        Apply(GpuOption.OverlaysOff);
        Assert.Equal(InstallResult.RebootRequired, _recorded[0].Result);
        string applied = _recorded[0].Id;

        Apply();

        Assert.Equal(["PC|OverlayTestMode=deleted"], _calls);
        var undone = Assert.Single(_recorded);
        Assert.Equal((InstallResult.RolledBack, Rollback.SourcePrefix + applied, Updater.RestartReason), (undone.Result, undone.Source, undone.Message));
        Assert.True(new UpdateOutcome(_recorded, UpdateStop.Completed).RebootRequired);

        Apply();
        Assert.Empty(_calls);
    }

    [Fact]
    public void Unticked_ValueChangedElsewhere_StaysAsItIs_AndTheUndoIsGone()
    {
        Apply(GpuOption.AudioSleepOff);
        var applied = _recorded[0];
        _values[$"{AudioId}|ConservationIdleTime"] = 30;
        _values[$"{AudioId}|PerformanceIdleTime"] = 30;

        Apply();

        Assert.Empty(_calls);
        Assert.Equal((InstallResult.RolledBack, null), (_recorded[0].Result, _recorded[0].Message));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, applied));
    }

    [Fact]
    public void Unticked_ThatCantBeTakenBack_IsSaid_AndCanBeTriedAgain()
    {
        Apply(GpuOption.OverlaysOff);
        var applied = _recorded[0];
        _ignoresWrite = _ => true;

        Apply();

        Assert.Equal((InstallResult.Failed, "OverlayTestMode did not change"), (_recorded[0].Result, _recorded[0].Message));
        Assert.True(HistoryRuns.IsRollback(_recorded[0]));
        _ignoresWrite = _ => false;
        Assert.True(Undo(applied).Succeeded);
    }

    [Fact]
    public void Undo_ThatStoppedHalfway_GoesOnWithTheRest()
    {
        Apply(GpuOption.AudioSleepOff);
        _ignoresWrite = key => key.EndsWith("PerformanceIdleTime", StringComparison.Ordinal);
        Assert.False(Undo(_recorded[0]).Succeeded);
        Assert.Equal(10u, _values[$"{AudioId}|ConservationIdleTime"]);

        _ignoresWrite = _ => false;
        Assert.True(Undo(_recorded[0]).Succeeded);
        Assert.Equal(10u, _values[$"{AudioId}|PerformanceIdleTime"]);
    }

    [Fact]
    public void AppliedAgain_AfterOneValueWasReset_StillUndoesBoth()
    {
        Apply(GpuOption.AudioSleepOff);
        _values[$"{AudioId}|PerformanceIdleTime"] = 4;
        Apply(GpuOption.AudioSleepOff);

        Assert.True(Undo(_recorded[0]).Succeeded);
        Assert.Equal((10u, 4u), (_values[$"{AudioId}|ConservationIdleTime"], _values[$"{AudioId}|PerformanceIdleTime"]));
    }

    [Fact]
    public void HistoryThatCantBeSaved_IsNotRecordedAsAFailedOption()
    {
        int tries = 0;
        Assert.Throws<IOException>(() => GpuOptionRun.ApplySettings(GpuDevices.From(_devices[0])!, [GpuOption.OverlaysOff], "Driver 1", false, _history, null, Calls(), null, _ =>
        {
            tries++;
            throw new IOException("in use");
        }));
        Assert.Equal(1, tries);
    }

    [Fact]
    public void WriteThatDoesNotStick_IsAFailure_AndTheRestIsPutBack()
    {
        _ignoresWrite = key => key.EndsWith("PerformanceIdleTime", StringComparison.Ordinal);

        Apply(GpuOption.AudioSleepOff, GpuOption.OverlaysOff);

        Assert.Equal(10u, _values[$"{AudioId}|ConservationIdleTime"]);
        Assert.Equal([InstallResult.Failed, InstallResult.RebootRequired], _recorded.Select(e => e.Result));
        Assert.Equal("PerformanceIdleTime did not change", _recorded[0].Message);
        Assert.False(GpuOptionRun.CanUndo(_history.Current, _recorded[0]));
    }

    [Fact]
    public void NoAudioDevice_IsAFailure_NotAnException()
    {
        _devices.RemoveAt(2);
        Apply(GpuOption.AudioSleepOff);
        Assert.Equal((InstallResult.Failed, "the card has no HDMI audio device"), (_recorded[0].Result, _recorded[0].Message));
    }

    [Fact]
    public void Ansel_DoneOnlyWhenTheToolConfirms()
    {
        _values[$"{CardId}|Ansel"] = 1;
        _ignoresWrite = _ => true;
        Apply(restartPending: false, GpuVendor.Nvidia, GpuOption.AnselOff);
        Assert.Equal(InstallResult.Failed, _recorded[0].Result);

        _ignoresWrite = _ => false;
        Apply(restartPending: false, GpuVendor.Nvidia, GpuOption.AnselOff);
        Assert.Equal(InstallResult.Installed, _recorded[0].Result);
        Assert.True(Undo(_recorded[0]).Succeeded);
        Assert.Equal(1u, _values[$"{CardId}|Ansel"]);
    }

    [Fact]
    public void Ansel_IsNotTriedWithTheOldDriver_WhileARestartIsPending()
    {
        _values[$"{CardId}|Ansel"] = 1;
        Apply(restartPending: true, GpuVendor.Nvidia, GpuOption.AnselOff);
        Assert.Empty(_calls);
        Assert.Equal(InstallResult.Failed, _recorded[0].Result);
    }

    private RollbackOutcome Undo(HistoryEntry entry) => GpuOptionRun.Undo(_history, entry, Calls(), new RunningWindows(DateTimeOffset.Now.AddHours(-1), null));

    [Fact]
    public void Undo_PutsTheOldValuesBack_Once()
    {
        Apply(GpuOption.AudioSleepOff);
        var entry = _recorded[0];
        Assert.True(GpuOptionRun.CanUndo(_history.Current, entry));

        var outcome = Undo(entry);

        Assert.True(outcome.Succeeded);
        Assert.False(outcome.RebootRequired);
        Assert.Equal((10u, 10u), (_values[$"{AudioId}|ConservationIdleTime"], _values[$"{AudioId}|PerformanceIdleTime"]));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, entry));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, outcome.Entry));
        Assert.False(Undo(entry).Succeeded);
    }

    [Fact]
    public void Undo_ValueChangedSince_IsNotOverwritten()
    {
        Apply(GpuOption.OverlaysOff);
        _values["PC|OverlayTestMode"] = 3;

        var outcome = Undo(_recorded[0]);

        Assert.True(outcome is { Succeeded: true, RebootRequired: false });
        Assert.Equal(3u, _values["PC|OverlayTestMode"]);
    }

    [Fact]
    public void Undo_OfThePcsSetting_WorksWithoutTheCard()
    {
        Apply(GpuOption.OverlaysOff);
        _devices.Clear();

        var outcome = Undo(_recorded[0]);

        Assert.True(outcome is { Succeeded: true, RebootRequired: true });
        Assert.False(_values.ContainsKey("PC|OverlayTestMode"));
    }

    [Fact]
    public void Undo_WritesOnlyTheOptionsOwnValues()
    {
        Apply(GpuOption.OverlaysOff);
        var entry = _recorded[0] with { Option = new HistoryOption("OverlaysOff", [new("SomethingElse", 1, 5)]) };

        Undo(entry);
        Assert.Equal(["PC|OverlayTestMode=5"], _calls);
    }

    [Fact]
    public void UnknownOption_FromANewerVersion_IsNoButton()
    {
        Apply(GpuOption.OverlaysOff);
        var entry = _recorded[0] with { Option = new HistoryOption("SomethingNew", []) };
        Assert.Null(GpuOptionRun.OptionOf(entry));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, entry));
        Assert.Contains("SomethingNew", LogLines.Entry(entry), StringComparison.Ordinal);
    }

    /// <summary>Crash Defender as a driver install leaves it: its device works and its package is in the store.</summary>
    private void InstallPart()
    {
        _devices.Add(new Device { InstanceId = @"ROOT\AMDLOG\0000", HardwareIds = [@"ROOT\AMDLOG"], Driver = new InstalledDriver { Version = "1" } });
        _parts[GpuOption.CrashDefenderOff] = Path.Combine("C:", "store", "amdfendr.inf_1");
    }

    private static LeftOutPart Part(GpuOption option) => new(AmdPart.Of(option)!, Path.Combine("C:", "x", "part", AmdPart.Of(option)!.InfName));

    private void RemoveParts(params GpuOption[] options) =>
        GpuOptionRun.RemoveParts(_devices[0], [.. options.Select(Part)], "Driver 1", _history, null, Calls(), Record);

    /// <summary>The next driver update takes the part out again; its autostart entry is only in the first copy by then.</summary>
    [Fact]
    public void APartTakenOutAgain_TakesTheSavedAutostartEntryAlong()
    {
        RemoveParts(GpuOption.NoiseSuppressionOff);
        string first = _recorded[0].BackupFolder!;
        _calls.Clear();

        RemoveParts(GpuOption.NoiseSuppressionOff);

        Assert.Equal(["save part True", $"keep autostart of {first} True", $"remove {AmdPart.Of(GpuOption.NoiseSuppressionOff)!.InfName}"], _calls);
    }

    [Fact]
    public void Parts_AreSavedBeforeTheyAreRemoved_OneFailureDoesNotStopTheOthers()
    {
        _remove = part => part.Option == GpuOption.CrashDefenderOff ? throw new IOException("in use") : true;

        RemoveParts(GpuOption.CrashDefenderOff, GpuOption.ControllerEmulationOff);

        Assert.Equal(["save part True", "remove amdfendr.inf", "save part True", "remove amdxe.inf"], _calls);
        Assert.Equal([InstallResult.Failed, InstallResult.RebootRequired], _recorded.Select(e => e.Result));
        Assert.All(_recorded, e => Assert.Equal(e.Id, e.BackupFolder));

        // The device of the failed one can be gone already, and its saved copy is the way back.
        Assert.All(_recorded, e => Assert.True(GpuOptionRun.CanUndo(_history.Current, e)));
    }

    [Fact]
    public void Part_Unticked_CameBackWithTheDriver_TheUndoIsGone()
    {
        RemoveParts(GpuOption.CrashDefenderOff);
        var applied = _recorded[0];
        InstallPart();

        Apply();

        Assert.StartsWith("autostart amdfendr.inf", Assert.Single(_calls), StringComparison.Ordinal);
        Assert.Equal(InstallResult.RolledBack, Assert.Single(_recorded).Result);
        Assert.False(GpuOptionRun.CanUndo(_history.Current, applied));
    }

    [Theory]
    [InlineData(CardId, GpuVendor.Amd)]
    [InlineData(@"HDAUDIO\FUNC_01&VEN_10DE&DEV_00A5", GpuVendor.Nvidia)]
    [InlineData(@"ROOT\X", null)]
    public void VendorOf_AlsoFromTheAudioDevice(string id, GpuVendor? vendor)
    {
        Apply(GpuOption.OverlaysOff);
        Assert.Equal(vendor, GpuOptionRun.VendorOf(_recorded[0] with { MatchedId = id }));
    }

    [Fact]
    public void Part_Undo_AddsTheSavedCopy_UnlessItIsBack()
    {
        RemoveParts(GpuOption.CrashDefenderOff);
        _calls.Clear();
        InstallPart();
        Assert.True(Undo(_recorded[0]).Succeeded);
        Assert.StartsWith("autostart amdfendr.inf", Assert.Single(_calls), StringComparison.Ordinal);

        _devices.RemoveAt(_devices.Count - 1);
        RemoveParts(GpuOption.CrashDefenderOff);
        _calls.Clear();
        _addNeedsRestart = true;
        Assert.True(Undo(_recorded[^1]) is { Succeeded: true, RebootRequired: true });
        Assert.Equal([$"add amdfendr.inf from {_recorded[^1].BackupFolder}", $"autostart amdfendr.inf from {_recorded[^1].BackupFolder}"], _calls);
    }

    [Fact]
    public void Options_DontCountAsDrivers()
    {
        var driver = new HistoryEntry("d", DateTimeOffset.Now, CardId, "Card", @"PCI\VEN_1002&DEV_73BF", new("1.0", null, null, "oem1.inf"), new("2.0", null, null, "oem2.inf"), "d", "Driver 1", InstallResult.Installed, null, null);
        _history.Add(driver);
        Apply(GpuOption.AudioSleepOff, GpuOption.OverlaysOff);
        RemoveParts(GpuOption.CrashDefenderOff, GpuOption.ControllerEmulationOff, GpuOption.NoiseSuppressionOff);

        Assert.True(Rollback.CanRollBack(_history.Current, _history.Current.Entries[0]));
        Assert.All(_history.Current.Entries.Skip(1), e => Assert.False(Rollback.CanRollBack(_history.Current, e)));
        var run = Assert.Single(HistoryRuns.From(_history.Current));
        Assert.Equal((1, 1, 6, 0), (run.Planned, run.Installed, run.Shown.Count, run.Folded.Count));
        Assert.Equal("1 installed, 0 kept the current driver, 0 not installed, options: 5 changed, 0 failed, restart needed", LogLines.Outcome(new UpdateOutcome(_history.Current.Entries, UpdateStop.Completed)).Summary);
    }

    private IReadOnlyList<GpuOptionChange> Changes(params GpuOption[] chosen) => GpuOptionRun.Changes(GpuDevices.From(_devices[0])!, chosen, _history.Current, Calls());

    private Task<UpdateOutcome> RunAsync(IReadOnlyList<GpuOptionChange> changes, RestorePointResult point = RestorePointResult.Created, bool cancelled = false)
    {
        _calls.Clear();
        _events.Clear();

        // As the app does for each run.
        _history = HistoryFile.OpenUnchecked(_history.Path);
        var restore = new RestorePointCalls(
            _ => (point, point == RestorePointResult.Created ? new RestorePointHandle(7, true) : null, null),
            () => "refused",
            _ =>
            {
                _calls.Add("point closed");
                return true;
            },
            TimeSpan.Zero);
        return GpuOptionRun.RunAsync(GpuDevices.From(_devices[0])!, changes, _history, new UpdateOptions(), new Updater.InlineProgress<UpdateEvent>(_events.Add), Calls(), restore, new CancellationToken(cancelled));
    }

    [Fact]
    public async Task WithoutDriver_ChangesOnlyWhatDiffers_ThenNothingIsLeft()
    {
        InstallPart();
        _parts.Remove(GpuOption.NoiseSuppressionOff);
        GpuOption[] chosen = [GpuOption.AudioSleepOff, GpuOption.CrashDefenderOff, GpuOption.NoiseSuppressionOff, GpuOption.OverlaysOff];
        _values["PC|OverlayTestMode"] = 5;

        var changes = Changes(chosen);
        Assert.Equal([new(GpuOption.AudioSleepOff, true), new(GpuOption.CrashDefenderOff, true)], changes);
        Assert.Empty(_calls);

        var outcome = await RunAsync(changes);

        Assert.Equal(["save amdfendr.inf_1 True", "remove amdfendr.inf", $"{AudioId}|ConservationIdleTime=0", $"{AudioId}|PerformanceIdleTime=0", $"restart {AudioId}", "point closed"], _calls);
        Assert.Equal(["CrashDefenderOff", "AudioSleepOff"], outcome.Entries.Select(e => e.Option!.Option));
        Assert.All(outcome.Entries, e => Assert.Equal((7L, InstallResult.Installed), (e.RestorePoint, e.Result)));
        Assert.Single(_events.OfType<GpuOptionsStarted>());
        Assert.Equal((LogResult.Succeeded, "options: 2 changed, 0 failed"), LogLines.Outcome(outcome));
        Assert.Empty(Changes(chosen));
    }

    [Fact]
    public async Task WithoutDriver_Unticked_PutsBackOnlyOwnChanges_AsARunOfItsOwn()
    {
        InstallPart();
        await RunAsync(Changes(GpuOption.AudioSleepOff, GpuOption.CrashDefenderOff, GpuOption.OverlaysOff));
        _values["PC|OverlayTestMode"] = 3;

        // WHY still listed as a device: Windows keeps a removed one until the restart.
        var changes = Changes(GpuOption.AudioSleepOff);
        Assert.Equal([new(GpuOption.CrashDefenderOff, false)], changes);
        var outcome = await RunAsync(changes);

        Assert.StartsWith("add amdfendr.inf from", _calls[0], StringComparison.Ordinal);
        Assert.Equal(["CrashDefenderOff"], outcome.Entries.Select(e => e.Option!.Option));
        Assert.Equal(0u, _values[$"{AudioId}|ConservationIdleTime"]);
        Assert.Equal(3u, _values["PC|OverlayTestMode"]);
        var runs = HistoryRuns.From(_history.Current);
        Assert.Equal([1, 3], runs.Select(r => r.Shown.Count));
        Assert.True(runs[0].IsRollback);
    }

    [Fact]
    public async Task WithoutDriver_PartThatCantBeSaved_Stays()
    {
        InstallPart();
        _saveError = "disk full";

        var outcome = await RunAsync(Changes(GpuOption.CrashDefenderOff));

        Assert.Equal(["point closed"], _calls);
        var entry = Assert.Single(outcome.Entries);
        Assert.Equal((InstallResult.Failed, "disk full", null), (entry.Result, entry.Message, entry.BackupFolder));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, entry));
        Assert.Equal(LogResult.Failed, LogLines.Outcome(outcome).Result);
    }

    [Theory]
    [InlineData(RestorePointResult.Failed, false, UpdateStop.NoRestorePoint)]
    [InlineData(RestorePointResult.Disabled, false, UpdateStop.NoRestorePoint)]
    [InlineData(RestorePointResult.Created, true, UpdateStop.Cancelled)]
    public async Task WithoutDriver_NoRestorePointOrCancelled_ChangesNothing(RestorePointResult point, bool cancelled, UpdateStop stop)
    {
        var outcome = await RunAsync([new(GpuOption.OverlaysOff, true)], point, cancelled);

        Assert.Equal(stop, outcome.Stop);
        Assert.Empty(outcome.Entries);
        Assert.Empty(_history.Current.Entries);
        Assert.DoesNotContain(_calls, c => c.StartsWith("PC|", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithoutDriver_PartThatCantBeLookedUp_DoesNotStopTheOthers()
    {
        _find = _ => throw new System.ComponentModel.Win32Exception("no scan");

        var changes = Changes(GpuOption.CrashDefenderOff, GpuOption.OverlaysOff);
        Assert.Equal([new(GpuOption.CrashDefenderOff, true), new(GpuOption.OverlaysOff, true)], changes);
        var outcome = await RunAsync(changes);

        Assert.Equal([InstallResult.Failed, InstallResult.RebootRequired], outcome.Entries.Select(e => e.Result));
        Assert.Equal((LogResult.Partly, "options: 1 changed, 1 failed, restart needed"), LogLines.Outcome(outcome));
    }

    [Fact]
    public async Task WithoutDriver_TakeBackWithoutItsDevice_IsAFailure_AndCanBeTriedAgain()
    {
        await RunAsync(Changes(GpuOption.AudioSleepOff));
        var applied = _history.Current.Entries[^1];
        var audio = _devices[2];
        var changes = Changes();
        _devices.RemoveAt(2);

        var outcome = await RunAsync(changes);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal((InstallResult.Failed, "the card has no HDMI audio device"), (entry.Result, entry.Message));
        Assert.True(HistoryRuns.IsRollback(entry));
        _devices.Insert(2, audio);
        Assert.True(GpuOptionRun.CanUndo(_history.Current, applied));
    }

    [Theory]
    [InlineData(GpuOption.AudioSleepOff, false)]
    [InlineData(GpuOption.OverlaysOff, true)]
    public void Undo_OfADriversSetting_WaitsForTheRestart(GpuOption option, bool succeeds)
    {
        Apply(option);
        var applied = _recorded[0];
        _history.Add(new HistoryEntry("d", DateTimeOffset.Now, CardId, "Card", @"PCI\VEN_1002&DEV_73BF", new("1.0", null, null, null), new("2.0", null, null, null), null, "Driver 1", InstallResult.RebootRequired, null, null));

        Assert.Equal(succeeds, Undo(applied).Succeeded);
        Assert.Equal(!succeeds, GpuOptionRun.CanUndo(_history.Current, applied));
    }

    [Fact]
    public async Task WithoutDriver_NothingToDo_NoRestorePoint()
    {
        await RunAsync([]);
        Assert.Empty(_calls);
        Assert.Empty(_events);
    }

    [Fact]
    public void Part_RemovedWithOneCard_IsPutBackFromAnother()
    {
        InstallPart();
        RemoveParts(GpuOption.CrashDefenderOff);
        var other = _devices[0] with { InstanceId = @"PCI\VEN_1002&DEV_164E\7&1&0" };
        _devices.Add(other);
        Assert.Equal([new(GpuOption.CrashDefenderOff, false)], GpuOptionRun.Changes(GpuDevices.From(other)!, [], _history.Current, Calls()));
    }

    [Theory]
    [InlineData(InstallResult.RebootRequired, GpuVendor.Amd, -1, true)]
    [InlineData(InstallResult.RebootRequired, GpuVendor.Amd, 1, false)]
    [InlineData(InstallResult.RebootRequired, GpuVendor.Nvidia, -1, false)]
    [InlineData(InstallResult.Installed, GpuVendor.Amd, -1, false)]
    public void DriverWaitsForRestart_OnlyThisMakersDriver_AndOnlyUntilTheRestart(InstallResult result, GpuVendor vendor, int startedHours, bool expected)
    {
        var now = DateTimeOffset.Now;
        _history.Add(new HistoryEntry("d", now, CardId, "Card", @"PCI\VEN_1002&DEV_73BF", new("1.0", null, null, null), new("2.0", null, null, null), null, "Driver 1", result, null, null));
        Assert.Equal(expected, GpuOptionRun.DriverWaitsForRestart(_history.Current, vendor, new RunningWindows(now.AddHours(startedHours), null)));
    }

    [Fact]
    public void DriverWaitsForRestart_NotForAnOption()
    {
        Apply(GpuOption.OverlaysOff);
        Assert.Equal(InstallResult.RebootRequired, _recorded[0].Result);
        Assert.False(GpuOptionRun.DriverWaitsForRestart(_history.Current, GpuVendor.Amd, new RunningWindows(DateTimeOffset.Now.AddHours(-1), null)));
    }

    [Fact]
    public void TakeOut_MovesThePartAway_AndOffTheList()
    {
        string package = Directory.CreateDirectory(Path.Combine(_dir, "package")).FullName;
        IReadOnlyList<string> files = [Path.Combine("inf", "main.inf"), Path.Combine("inf", "amdfendr", "amdfendr.inf"), Path.Combine("inf", "amdfendr", "amdfendr.sys"), Path.Combine("inf", "amdfendrX.txt")];
        foreach (string file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(package, file))!);
            File.WriteAllText(Path.Combine(package, file), "x");
        }

        Assert.SkipUnless(OperatingSystem.IsWindows(), "The package's paths are Windows paths.");
        var parts = AmdDriverInstall.TakeOut([GpuOption.CrashDefenderOff, GpuOption.NoiseSuppressionOff], package, ref files, new Updater.InlineProgress<UpdateEvent>(_events.Add));

        Assert.Equal([@"inf\main.inf", @"inf\amdfendrX.txt"], files);
        Assert.False(Directory.Exists(Path.Combine(package, "inf", "amdfendr")));
        Assert.True(File.Exists(Assert.Single(parts).InfPath));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(parts[0].InfPath)!, "amdfendr.sys")));
        Assert.Equal(GpuOption.NoiseSuppressionOff, Assert.IsType<GpuOptionNote>(Assert.Single(_events)).Option);
    }

    /// <summary>A second card of the same model in another slot, with its own HDMI audio (same IDs, other parent).</summary>
    private (Device Card, Device Audio) AddSecondCard()
    {
        var card = _devices[0] with { InstanceId = @"PCI\VEN_1002&DEV_73BF\6&2&0", ParentInstanceId = "PCI\\BUS2" };
        var bus = _devices[1] with { InstanceId = @"PCI\VEN_1002&DEV_AB28\6&2&1", ParentInstanceId = "PCI\\BUS2" };
        var audio = _devices[2] with { InstanceId = @"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01\7&2", ParentInstanceId = bus.InstanceId };
        _devices.AddRange([card, bus, audio]);
        (_values[$"{audio.InstanceId}|ConservationIdleTime"], _values[$"{audio.InstanceId}|PerformanceIdleTime"]) = (10, 10);
        return (card, audio);
    }

    [Fact]
    public void TwoEqualCards_AudioSleep_OfOneCard_LeavesTheOtherAlone()
    {
        var (second, secondAudio) = AddSecondCard();

        Apply(GpuOption.AudioSleepOff);

        Assert.DoesNotContain(_calls, c => c.Contains(secondAudio.InstanceId, StringComparison.Ordinal));
        Assert.Equal(AudioId, Assert.Single(_recorded).DeviceInstanceId);
        Assert.Equal((10u, 10u), (_values[$"{secondAudio.InstanceId}|ConservationIdleTime"], _values[$"{secondAudio.InstanceId}|PerformanceIdleTime"]));
        Assert.Empty(Changes(GpuOption.AudioSleepOff));
        Assert.Equal([new(GpuOption.AudioSleepOff, true)], GpuOptionRun.Changes(GpuDevices.From(second)!, [GpuOption.AudioSleepOff], _history.Current, Calls()));
    }

    [Fact]
    public void TwoEqualCards_UndoOfOneCard_PutsBackOnlyItsOwnAudio()
    {
        var (second, secondAudio) = AddSecondCard();
        Apply(GpuOption.AudioSleepOff);
        var first = _recorded[0];
        GpuOptionRun.ApplySettings(GpuDevices.From(second)!, [GpuOption.AudioSleepOff], "Driver 1", false, _history, null, Calls(), null, Record);
        Assert.Equal(secondAudio.InstanceId, _recorded[^1].DeviceInstanceId);

        Assert.True(Undo(first).Succeeded);

        Assert.Equal((10u, 0u), (_values[$"{AudioId}|ConservationIdleTime"], _values[$"{secondAudio.InstanceId}|ConservationIdleTime"]));
        Assert.True(GpuOptionRun.CanUndo(_history.Current, _recorded[^1]));
    }

    [Fact]
    public void AmdAndNvidia_TheSettingOfThePc_IsOneChange_AndEitherCardTakesItBack()
    {
        Apply(GpuOption.OverlaysOff);
        var nvidia = new Device { InstanceId = @"PCI\VEN_10DE&DEV_2786\4&9&0", FriendlyName = "NVIDIA GeForce RTX 4070", ClassName = "Display", ParentInstanceId = "PCI\\BUS3", Address = 0, HardwareIds = [@"PCI\VEN_10DE&DEV_2786"] };
        _devices.Add(nvidia);
        var card = GpuDevices.From(nvidia)!;

        Assert.Empty(GpuOptionRun.Changes(card, [GpuOption.OverlaysOff], _history.Current, Calls()));
        Assert.Equal([new(GpuOption.OverlaysOff, false)], GpuOptionRun.Changes(card, [], _history.Current, Calls()));
    }

    private GpuOptionStatus State(GpuOption option) =>
        GpuOptionStates.Read(GpuDevices.From(_devices[0])!, _history.Current, Calls()).Single(s => s.Option == option);

    private void AllPartsInstalled()
    {
        foreach (var part in AmdPart.All)
        {
            _parts[part.Option] = Path.Combine(_dir, Path.GetFileNameWithoutExtension(part.InfName));
        }
    }

    [Fact]
    public void States_AsAmdShipsIt_AreAllOff()
    {
        AllPartsInstalled();

        var states = GpuOptionStates.Read(GpuDevices.From(_devices[0])!, _history.Current, Calls());

        Assert.Equal(GpuOptions.For(GpuVendor.Amd).Where(o => o != GpuOption.BugReportToolOff), states.Select(s => s.Option));
        Assert.All(states, s => Assert.Equal(new GpuOptionStatus(s.Option, GpuOptionState.Off, false), s));
    }

    [Fact]
    public void State_SetOutsideDydus_IsOn_NotByDydus_AndAfterApply_ByDydus()
    {
        AllPartsInstalled();
        (_values[$"{AudioId}|ConservationIdleTime"], _values[$"{AudioId}|PerformanceIdleTime"]) = (0, 0);
        Assert.Equal(new GpuOptionStatus(GpuOption.AudioSleepOff, GpuOptionState.On, false), State(GpuOption.AudioSleepOff));

        ResetAudio();
        Apply(GpuOption.AudioSleepOff);

        Assert.Equal(new GpuOptionStatus(GpuOption.AudioSleepOff, GpuOptionState.On, true), State(GpuOption.AudioSleepOff));
    }

    [Fact]
    public void State_HalfSet_IsOther()
    {
        _values[$"{AudioId}|PerformanceIdleTime"] = 0;

        Assert.Equal(new GpuOptionStatus(GpuOption.AudioSleepOff, GpuOptionState.Other, false, GpuOptionStateNote.OtherValue), State(GpuOption.AudioSleepOff));
    }

    [Fact]
    public void State_NoAudioDevice_IsUnknown()
    {
        _devices.RemoveAt(2);

        Assert.Equal(GpuOptionStateNote.NoAudioDevice, State(GpuOption.AudioSleepOff).Note);
    }

    [Theory]
    [InlineData(5u, null, GpuOptionState.On, GpuOptionStateNote.None)]
    [InlineData(3u, null, GpuOptionState.Other, GpuOptionStateNote.OtherValue)]
    [InlineData(null, 1u, GpuOptionState.Other, GpuOptionStateNote.OverlaysDisabledOtherWay)]
    [InlineData(null, 0u, GpuOptionState.Off, GpuOptionStateNote.None)]
    [InlineData(null, null, GpuOptionState.Off, GpuOptionStateNote.None)]
    public void State_Mpo_ReadsBothValues(uint? testMode, uint? disableOverlays, GpuOptionState state, GpuOptionStateNote note)
    {
        if (testMode is { } mode)
        {
            _values["PC|OverlayTestMode"] = mode;
        }

        if (disableOverlays is { } disable)
        {
            _values["PC|DisableOverlays"] = disable;
        }

        Assert.Equal(new GpuOptionStatus(GpuOption.OverlaysOff, state, false, note), State(GpuOption.OverlaysOff));
    }

    [Fact]
    public void State_PartGone_IsOn_ItsServiceDisabled_IsOnWithANote()
    {
        AllPartsInstalled();
        _parts.Remove(GpuOption.ControllerEmulationOff);
        _services["AMD Crash Defender Service"] = 4;
        _services["AMDXE"] = 4;

        Assert.Equal(new GpuOptionStatus(GpuOption.ControllerEmulationOff, GpuOptionState.On, false), State(GpuOption.ControllerEmulationOff));
        Assert.Equal(new GpuOptionStatus(GpuOption.CrashDefenderOff, GpuOptionState.On, false, GpuOptionStateNote.ServiceDisabled), State(GpuOption.CrashDefenderOff));

        _services["AMD Crash Defender Service"] = 2;
        Assert.Equal(GpuOptionState.Off, State(GpuOption.CrashDefenderOff).State);
    }

    [Fact]
    public void State_PartRemovedByDydus_IsOnByDydus()
    {
        AllPartsInstalled();
        RemoveParts(GpuOption.CrashDefenderOff);

        Assert.Equal(new GpuOptionStatus(GpuOption.CrashDefenderOff, GpuOptionState.On, true), State(GpuOption.CrashDefenderOff));
    }

    [Fact]
    public void State_DriverStoreUnreadable_IsUnknown()
    {
        _find = _ => throw new IOException("the driver store could not be read");

        Assert.Equal(new GpuOptionStatus(GpuOption.NoiseSuppressionOff, GpuOptionState.Unknown, false, GpuOptionStateNote.CannotRead), State(GpuOption.NoiseSuppressionOff));
    }

    [Theory]
    [InlineData(GpuOption.DlssIndicator, 0x400u, GpuOptionState.On)]
    [InlineData(GpuOption.DlssIndicator, 1u, GpuOptionState.Other)]
    [InlineData(GpuOption.DlssIndicator, null, GpuOptionState.Off)]
    [InlineData(GpuOption.AnselOff, 0u, GpuOptionState.On)]
    [InlineData(GpuOption.AnselOff, 1u, GpuOptionState.Off)]
    [InlineData(GpuOption.AudioSleepOff, 4u, GpuOptionState.Off)]
    public void Classify_KnowsTheMakersValues(GpuOption option, uint? data, GpuOptionState expected)
    {
        var setting = GpuSetting.Of(option)!;

        Assert.Equal(expected, GpuOptionStates.Classify(setting, [.. setting.Values.Select(v => (v, data))]));
    }

    private GpuDevice AddNvidia()
    {
        _devices.Add(new Device { InstanceId = @"PCI\VEN_10DE&DEV_2786\4&9&0", FriendlyName = "NVIDIA GeForce RTX 4070", ClassName = "Display", ParentInstanceId = "PCI\\BUS3", Address = 0, HardwareIds = [@"PCI\VEN_10DE&DEV_2786"] });
        return GpuDevices.From(_devices[^1])!;
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]

    // Only a driver install brings it, so "Apply" has nothing to do.
    [InlineData(false, true, false)]
    public void PhysX_IsAChangeOnlyWhenItIsInstalledAndUnticked(bool installed, bool ticked, bool change)
    {
        var card = AddNvidia();
        _physX = installed;

        Assert.Equal(installed ? GpuOptionState.On : GpuOptionState.Off, GpuOptionStates.Read(card, _history.Current, Calls()).Single(s => s.Option == GpuOption.PhysX).State);
        var changes = GpuOptionRun.Changes(card, ticked ? [GpuOption.PhysX] : [], _history.Current, Calls());

        Assert.Equal(change ? [new GpuOptionChange(GpuOption.PhysX, false)] : [], changes);
    }

    [Theory]
    [InlineData(null, InstallResult.RolledBack)]
    [InlineData("NVIDIA did not sign it", InstallResult.Failed)]
    public async Task PhysX_Unticked_IsUninstalled_WithAnEntryThatHasNoUndo(string? error, InstallResult expected)
    {
        var card = AddNvidia();
        (_physX, _physXError) = (true, error);

        var outcome = await GpuOptionRun.RunAsync(card, [new(GpuOption.PhysX, false)], _history, new UpdateOptions(SkipRestorePoint: true), null, Calls(), RestorePointCalls.Windows, TestContext.Current.CancellationToken);

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal((expected, error, card.Device.InstanceId), (entry.Result, entry.Message, entry.DeviceInstanceId));
        Assert.Equal(["uninstall PhysX"], _calls);
        Assert.False(GpuOptionRun.CanUndo(_history.Current, entry));
    }

    [Fact]
    public void PhysX_ADriverInstallWithoutItsTick_LeavesItThere()
    {
        var card = AddNvidia();
        _physX = true;

        GpuOptionRun.ApplySettings(card, [], "Driver 1", false, _history, null, Calls(), null, Record);

        Assert.Empty(_calls);
        Assert.True(_physX);
    }

    [Fact]
    public async Task BugReportTool_Ticked_IsTakenAway_AndTheUndoPutsItBack()
    {
        _bugReportTool = true;
        Assert.Equal(new GpuOptionStatus(GpuOption.BugReportToolOff, GpuOptionState.Off, false), State(GpuOption.BugReportToolOff));
        Assert.Equal([new(GpuOption.BugReportToolOff, true)], Changes(GpuOption.BugReportToolOff));

        var entry = Assert.Single((await RunAsync(Changes(GpuOption.BugReportToolOff))).Entries);

        Assert.Equal((InstallResult.Installed, entry.Id), (entry.Result, entry.BackupFolder));
        Assert.Equal(new GpuOptionStatus(GpuOption.BugReportToolOff, GpuOptionState.On, true), State(GpuOption.BugReportToolOff));
        Assert.Empty(Changes(GpuOption.BugReportToolOff));
        Assert.Equal([new(GpuOption.BugReportToolOff, false)], Changes());

        Assert.Equal(InstallResult.RolledBack, Undo(entry).Entry.Result);

        Assert.Equal([$"take report tool to {entry.Id}", $"report tool from {entry.Id}"], _calls.Where(c => c.Contains("report tool", StringComparison.Ordinal)));
        Assert.Equal(GpuOptionState.Off, State(GpuOption.BugReportToolOff).State);
    }

    [Fact]
    public async Task BugReportTool_ThatStays_HasNoUndo()
    {
        (_bugReportTool, _bugReportToolError) = (true, "it is running");

        var entry = Assert.Single((await RunAsync(Changes(GpuOption.BugReportToolOff))).Entries);

        Assert.Equal((InstallResult.Failed, "it is running"), (entry.Result, entry.Message));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, entry));
        Assert.Equal(GpuOptionState.Off, State(GpuOption.BugReportToolOff).State);
    }

    [Fact]
    public void BugReportTool_NotThere_IsNotOffered_AndADriverInstallSkipsIt()
    {
        Assert.DoesNotContain(GpuOptionStates.Read(GpuDevices.From(_devices[0])!, _history.Current, Calls()), s => s.Option == GpuOption.BugReportToolOff);
        Assert.Empty(Changes(GpuOption.BugReportToolOff));

        Apply(GpuOption.BugReportToolOff);

        Assert.Empty(_recorded);
    }

    private Task<UpdateOutcome> InstallAppAsync(Func<Task<AmdFetched>> fetch, params GpuOptionChange[] more) => GpuOptionRun.RunAsync(
        GpuDevices.From(_devices[0])!,
        [new(GpuOption.AmdSoftware, true), .. more],
        _history,
        new UpdateOptions(SkipRestorePoint: true),
        new Updater.InlineProgress<UpdateEvent>(_events.Add),
        Calls(),
        RestorePointCalls.Windows,
        TestContext.Current.CancellationToken,
        fetch);

    /// <summary>A package whose app goes in as <paramref name="install"/> says.</summary>
    private Func<Task<AmdFetched>> Package(Func<AmdAppResult> install) => () => Task.FromResult(new AmdFetched(
        _ => throw new InvalidOperationException("no part was asked for"),
        () =>
        {
            _calls.Add("install app");
            var result = install();
            _app = AmdAppState.Alone;
            return result;
        }));

    [Theory]
    [InlineData(false, InstallResult.Installed, null)]
    [InlineData(true, InstallResult.RebootRequired, Updater.RestartReason)]
    public async Task App_Ticked_GoesInFromThePackage_AndTheUndoUninstallsIt(bool restart, InstallResult result, string? message)
    {
        Assert.Equal(new GpuOptionStatus(GpuOption.AmdSoftware, GpuOptionState.Off, false), State(GpuOption.AmdSoftware));
        Assert.Equal([new(GpuOption.AmdSoftware, true)], Changes(GpuOption.AmdSoftware));

        var entry = Assert.Single((await InstallAppAsync(Package(() => restart ? AmdAppResult.RestartNeeded : AmdAppResult.Installed))).Entries);

        Assert.Equal((result, message, CardId), (entry.Result, entry.Message, entry.DeviceInstanceId));
        Assert.Single(_events.OfType<GpuAppInstallStarted>());
        Assert.Equal(new GpuOptionStatus(GpuOption.AmdSoftware, GpuOptionState.On, true, GpuOptionStateNote.Installed), State(GpuOption.AmdSoftware));
        Assert.Empty(Changes(GpuOption.AmdSoftware));
        Assert.True(GpuOptionRun.CanUndo(_history.Current, entry));

        _appNeedsRestart = restart;
        var undone = Undo(entry);

        Assert.Equal((InstallResult.RolledBack, restart), (undone.Entry.Result, undone.RebootRequired));
        Assert.Equal(["install app", "uninstall app"], _calls);
        Assert.Equal(GpuOptionState.Off, State(GpuOption.AmdSoftware).State);
    }

    [Fact]
    public void App_IsRecordedWithTheNameTheCardHasAfterTheDriver()
    {
        var nameless = _devices[0] with { FriendlyName = null };

        GpuOptionRun.InstallApp(nameless, "Driver 1", _history, null, Calls() with { InstallApp = () => AmdAppResult.Installed }, null, Record);

        Assert.Equal("AMD Radeon RX 6800 XT", Assert.Single(_recorded).DeviceName);
    }

    [Fact]
    public async Task App_GoesInAfterThePartsAreGone()
    {
        // Its MSI writes the autostart entry of noise suppression, which is cleaned up only when the part is not there.
        await InstallAppAsync(Package(() => AmdAppResult.Installed), new(GpuOption.NoiseSuppressionOff, true), new(GpuOption.OverlaysOff, true));

        Assert.Equal("install app", _calls[^1]);
        Assert.Contains("remove amdfdans.inf", _calls);
    }

    [Fact]
    public async Task App_ThatDidNotGoIn_IsAFailureWithoutAnUndo_AndTheOthersAreDone()
    {
        var outcome = await InstallAppAsync(Package(() => throw new IOException("Windows Installer ended with code 1603")), new GpuOptionChange(GpuOption.OverlaysOff, true));

        var entry = Assert.Single(outcome.Entries, e => GpuOptionRun.OptionOf(e) == GpuOption.AmdSoftware);
        Assert.Equal((InstallResult.Failed, "Windows Installer ended with code 1603"), (entry.Result, entry.Message));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, entry));
        Assert.Equal(InstallResult.RebootRequired, Assert.Single(outcome.Entries, e => GpuOptionRun.OptionOf(e) == GpuOption.OverlaysOff).Result);
    }

    [Fact]
    public async Task App_DownloadFailed_SaysWhy()
    {
        var entry = Assert.Single((await InstallAppAsync(() => throw new InvalidDataException("not signed by AMD"))).Entries);

        Assert.Equal((InstallResult.Failed, "not signed by AMD"), (entry.Result, entry.Message));
    }

    [Theory]
    [InlineData("SameIsThere")]
    [InlineData("NewerIsThere")]
    public async Task App_ThisVersionOrANewerOneIsThere_NothingIsRecorded(string result)
    {
        Assert.Empty((await InstallAppAsync(Package(() => Enum.Parse<AmdAppResult>(result)))).Entries);

        Assert.Equal(GpuOption.AmdSoftware, Assert.Single(_events.OfType<GpuOptionNote>()).Option);
    }

    [Theory]
    [InlineData(null, InstallResult.RolledBack)]
    [InlineData("Windows Installer ended with code 1603", InstallResult.Failed)]
    public async Task App_InstalledOutside_Unticked_IsUninstalled_WithAnEntryThatHasNoUndo(string? error, InstallResult expected)
    {
        (_app, _appError) = (AmdAppState.Alone, error);
        Assert.Equal(new GpuOptionStatus(GpuOption.AmdSoftware, GpuOptionState.On, false, GpuOptionStateNote.Installed), State(GpuOption.AmdSoftware));
        Assert.Equal([new(GpuOption.AmdSoftware, false)], Changes());

        var entry = Assert.Single((await RunAsync(Changes())).Entries);

        Assert.Equal((expected, error, GpuOptionRun.AppSource), (entry.Result, entry.Message, entry.Source));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, entry));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void App_OfAmdsOwnSetup_IsNeverChanged(bool ticked)
    {
        _app = AmdAppState.MakersSetup;

        Assert.Equal(new GpuOptionStatus(GpuOption.AmdSoftware, GpuOptionState.On, false, GpuOptionStateNote.MakersSetup), State(GpuOption.AmdSoftware));
        Assert.Empty(Changes(ticked ? [GpuOption.AmdSoftware] : []));
    }

    [Fact]
    public async Task App_ADriverInstallWithoutTheTick_UninstallsOnlyTheOneDydusInstalled()
    {
        _app = AmdAppState.Alone;
        Apply();
        Assert.Empty(_calls);

        _app = AmdAppState.None;
        await InstallAppAsync(Package(() => AmdAppResult.Installed));
        Apply(GpuOption.AmdSoftware);
        Assert.Empty(_calls);

        Apply();
        Assert.Equal(["uninstall app"], _calls);
        Assert.Equal(InstallResult.RolledBack, Assert.Single(_recorded).Result);
    }

    [Fact]
    public async Task App_ReplacedByAmdsOwnSetup_IsLeftAloneByEveryLaterDriver_AndAnUndoSaysWhy()
    {
        var entry = Assert.Single((await InstallAppAsync(Package(() => AmdAppResult.Installed))).Entries);
        _app = AmdAppState.MakersSetup;

        Apply();

        Assert.Empty(_recorded);
        Assert.Empty(_calls);
        Assert.Equal(GpuOption.AmdSoftware, Assert.Single(_events.OfType<GpuOptionNote>()).Option);

        var undone = Undo(entry).Entry;
        Assert.Equal((InstallResult.Failed, "AMD's own setup"), (undone.Result, undone.Message));
        Assert.Equal(AmdAppState.MakersSetup, _app);
    }

    [Fact]
    public async Task App_GoneMeanwhile_IsUndoneWithoutAnUninstall()
    {
        var entry = Assert.Single((await InstallAppAsync(Package(() => AmdAppResult.Installed))).Entries);
        _app = AmdAppState.None;

        Assert.Equal(InstallResult.RolledBack, Undo(entry).Entry.Result);
        Assert.DoesNotContain("uninstall app", _calls);
    }

    private Task<UpdateOutcome> BringBackAsync(Func<Task<AmdFetched>> fetch, CancellationToken ct) => GpuOptionRun.RunAsync(
        GpuDevices.From(_devices[0])!,
        [new(GpuOption.ControllerEmulationOff, false), new(GpuOption.OverlaysOff, true)],
        _history,
        new UpdateOptions(SkipRestorePoint: true),
        new Updater.InlineProgress<UpdateEvent>(_events.Add),
        Calls(),
        RestorePointCalls.Windows,
        ct,
        fetch);

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, Updater.RestartReason)]
    public async Task Part_RemovedOutside_ComesBackFromTheDownloadedPackage(bool restart, string? message)
    {
        _parts.Remove(GpuOption.ControllerEmulationOff);
        var added = new List<GpuOption>();

        var outcome = await BringBackAsync(
            () => Task.FromResult(new AmdFetched(
                part =>
                {
                    added.Add(part.Option);
                    return restart;
                },
                null)),
            TestContext.Current.CancellationToken);

        Assert.Equal([GpuOption.ControllerEmulationOff], added);
        var entry = Assert.Single(outcome.Entries, e => GpuOptionRun.OptionOf(e) == GpuOption.ControllerEmulationOff);
        Assert.Equal((InstallResult.RolledBack, message, GpuOptionRun.OutsideSource), (entry.Result, entry.Message, entry.Source));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, entry));
    }

    [Fact]
    public async Task Part_DownloadFailed_OnlyThePartFails()
    {
        _parts.Remove(GpuOption.ControllerEmulationOff);

        var outcome = await BringBackAsync(() => throw new InvalidDataException("not signed by AMD"), TestContext.Current.CancellationToken);

        // Said before the other changes start, so its row does not look busy meanwhile.
        Assert.Equal(new NotGoingIn(0, "not signed by AMD"), _events[0]);
        Assert.IsType<RunEnding>(_events[^1]);
        Assert.Equal(
            [(GpuOption.ControllerEmulationOff, false, "not signed by AMD"), (GpuOption.OverlaysOff, true, null)],
            outcome.Entries.OrderBy(e => GpuOptionRun.OptionOf(e)).Select(e => (GpuOptionRun.OptionOf(e)!.Value, e.Result != InstallResult.Failed, e.Result == InstallResult.Failed ? e.Message : null)));
    }

    [Fact]
    public async Task Part_DownloadCancelled_ChangesNothing()
    {
        _parts.Remove(GpuOption.ControllerEmulationOff);
        using var cancel = new CancellationTokenSource();

        var outcome = await BringBackAsync(
            async () =>
            {
                await cancel.CancelAsync();
                throw new OperationCanceledException(cancel.Token);
            },
            cancel.Token);

        Assert.Equal(UpdateStop.Cancelled, outcome.Stop);
        Assert.Empty(outcome.Entries);
        Assert.Empty(_calls);
    }

    [Fact]
    public void Part_NeedsADownload_OnlyWhenItIsGoneAndDydusDidNotRemoveIt()
    {
        var card = GpuDevices.From(_devices[0])!;
        GpuOptionChange[] back = [new(GpuOption.CrashDefenderOff, false), new(GpuOption.ControllerEmulationOff, false), new(GpuOption.NoiseSuppressionOff, true), new(GpuOption.OverlaysOff, false)];

        // AMD Software comes only from the package, and leaves without one.
        Assert.Equal([GpuOption.AmdSoftware], AmdPartDownload.Missing(card, [new(GpuOption.AmdSoftware, true)], _history.Current, _ => null));
        Assert.Empty(AmdPartDownload.Missing(card, [new(GpuOption.AmdSoftware, false)], _history.Current, _ => null));

        IReadOnlyList<GpuOption> Missing() => AmdPartDownload.Missing(card, back, _history.Current, part => _parts.GetValueOrDefault(part.Option));
        Assert.Empty(Missing());

        RemoveParts(GpuOption.CrashDefenderOff);
        _parts.Remove(GpuOption.CrashDefenderOff);
        _parts.Remove(GpuOption.ControllerEmulationOff);
        _parts.Remove(GpuOption.NoiseSuppressionOff);

        Assert.Equal([GpuOption.ControllerEmulationOff], Missing());
    }

    [Theory]
    [InlineData("25.10.45.29-261112a-206089C-AMD-Software-Adrenalin-Edition", true)]
    [InlineData(" 25.10.45.29-261112A-206089C-AMD-Software-Adrenalin-Edition ", true)]
    [InlineData("25.10.45.29-261112a-206090C-AMD-Software-Adrenalin-Edition", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Part_OnlyFromTheInstalledRelease(string? installed, bool same) =>
        Assert.Equal(same, AmdPartDownload.IsRelease(
            new GpuDriverOffer
            {
                Vendor = GpuVendor.Amd,
                Channel = GpuChannel.Recommended,
                Title = "AMD",
                Version = "26.11.2",
                Date = new DateOnly(2026, 11, 18),
                InternalBuild = "25.10.45.29-261112a-206089C-AMD-Software-Adrenalin-Edition",
            },
            installed));

    [Theory]
    [InlineData(GpuOptionStateNote.Installed, true)]
    [InlineData(GpuOptionStateNote.MakersSetup, false)]
    public void AsChoice_AppOfAmdsOwnSetup_IsNoChoice(GpuOptionStateNote note, bool chosen)
    {
        // WHY it matters: a chosen option is listed in the question before a driver install, and this app is not touched.
        var next = GpuOptionStates.AsChoice(
            AppSettings.Default.WithOption(GpuVendor.Amd, GpuOption.AmdSoftware, !chosen),
            [(GpuVendor.Amd, [new(GpuOption.AmdSoftware, GpuOptionState.On, false, note)])]);

        Assert.Equal(chosen, next.OptionsFor(GpuVendor.Amd).Contains(GpuOption.AmdSoftware));
    }

    [Fact]
    public void AsChoice_TakesWhatWindowsHas_AndKeepsTheChoiceItCantRead()
    {
        var settings = AppSettings.Default
            .WithOption(GpuVendor.Amd, GpuOption.AudioSleepOff, true)
            .WithOption(GpuVendor.Amd, GpuOption.CrashDefenderOff, true);

        var next = GpuOptionStates.AsChoice(settings, [(GpuVendor.Amd,
        [
            new(GpuOption.AudioSleepOff, GpuOptionState.Unknown, false),
            new(GpuOption.CrashDefenderOff, GpuOptionState.Other, false),
            new(GpuOption.OverlaysOff, GpuOptionState.On, false),
            new(GpuOption.NoiseSuppressionOff, GpuOptionState.Off, false),
        ])]);

        Assert.Equal(new[] { GpuOption.AudioSleepOff, GpuOption.OverlaysOff }.Order(), next.OptionsFor(GpuVendor.Amd).Order());

        // One setting of the whole PC, so the other maker's tick says the same.
        Assert.Equal([GpuOption.OverlaysOff], next.OptionsFor(GpuVendor.Nvidia));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AsChoice_TwoCardsOfOneMakerThatDiffer_KeepTheirSharedTick(bool chosen)
    {
        var settings = AppSettings.Default.WithOption(GpuVendor.Amd, GpuOption.AudioSleepOff, chosen);

        Assert.Same(settings, GpuOptionStates.AsChoice(settings,
        [
            (GpuVendor.Amd, [new(GpuOption.AudioSleepOff, GpuOptionState.On, false)]),
            (GpuVendor.Amd, [new(GpuOption.AudioSleepOff, GpuOptionState.Off, false)]),
        ]));
    }

    [Fact]
    public void AsChoice_NothingDiffers_IsTheSameObject()
    {
        var settings = AppSettings.Default.WithOption(GpuVendor.Nvidia, GpuOption.AnselOff, true);

        Assert.Same(settings, GpuOptionStates.AsChoice(settings, [(GpuVendor.Nvidia,
            [new(GpuOption.AnselOff, GpuOptionState.On, true), new(GpuOption.DlssIndicator, GpuOptionState.Off, false)])]));
    }

    [Fact]
    public async Task Unticked_SetOutsideDydus_IsPutBackToTheMakersValue_OnceAndAsAnUndo()
    {
        _values["PC|OverlayTestMode"] = 5;
        Assert.Equal(new GpuOptionStatus(GpuOption.OverlaysOff, GpuOptionState.On, false), State(GpuOption.OverlaysOff));
        Assert.Empty(Changes(GpuOption.OverlaysOff));

        var changes = Changes();
        Assert.Equal([new(GpuOption.OverlaysOff, false)], changes);
        var outcome = await RunAsync(changes);

        Assert.Equal(["PC|OverlayTestMode=deleted", "point closed"], _calls);
        var entry = Assert.Single(outcome.Entries);
        Assert.Equal((InstallResult.RolledBack, GpuOptionRun.OutsideSource, Updater.RestartReason), (entry.Result, entry.Source, entry.Message));
        Assert.True(HistoryRuns.IsRollback(entry));
        Assert.False(GpuOptionRun.CanUndo(_history.Current, entry));
        Assert.Empty(Changes());
    }

    [Fact]
    public async Task Unticked_AudioSleepOffOutsideDydus_GetsTheTimesOfTheDriversInf()
    {
        (_values[$"{AudioId}|ConservationIdleTime"], _values[$"{AudioId}|PerformanceIdleTime"]) = (0, 0);

        var outcome = await RunAsync(Changes());

        Assert.Equal([$"{AudioId}|ConservationIdleTime=10", $"{AudioId}|PerformanceIdleTime=10", $"restart {AudioId}", "point closed"], _calls);
        Assert.Equal(InstallResult.RolledBack, Assert.Single(outcome.Entries).Result);
    }

    [Fact]
    public async Task Unticked_MakersValueUnknown_IsAFailure_AndNothingIsWritten()
    {
        (_values[$"{AudioId}|ConservationIdleTime"], _values[$"{AudioId}|PerformanceIdleTime"]) = (0, 0);
        _maker = (_, _, _) => throw new InvalidDataException("the driver's INF sets ConservationIdleTime to more than one value");

        var outcome = await RunAsync(Changes());

        Assert.Equal(["point closed"], _calls);
        var entry = Assert.Single(outcome.Entries);
        Assert.Equal((InstallResult.Failed, "the driver's INF sets ConservationIdleTime to more than one value"), (entry.Result, entry.Message));
        Assert.True(HistoryRuns.IsRollback(entry));
        Assert.Equal([new(GpuOption.AudioSleepOff, false)], Changes());
    }

    [Fact]
    public void AnotherProgramsValue_IsLeftAloneUnticked_AndChangedOnlyWhenTicked()
    {
        _values["PC|OverlayTestMode"] = 3;

        Assert.Empty(Changes());
        Assert.Equal([new(GpuOption.OverlaysOff, true)], Changes(GpuOption.OverlaysOff));
    }

    [Fact]
    public async Task PartWithItsServiceDisabledOutsideDydus_StaysTicked_AndUntickedGetsItsStartTypeBack()
    {
        _services["AMD Crash Defender Service"] = 4;

        Assert.Empty(Changes(GpuOption.CrashDefenderOff));
        var changes = Changes();
        Assert.Equal([new(GpuOption.CrashDefenderOff, false)], changes);
        var outcome = await RunAsync(changes);

        Assert.Equal(["service AMD Crash Defender Service from amdfendr", "point closed"], _calls);
        var entry = Assert.Single(outcome.Entries);
        Assert.Equal((InstallResult.RolledBack, GpuOptionRun.OutsideSource, null), (entry.Result, entry.Source, entry.Message));
        Assert.Empty(Changes());
    }

    [Fact]
    public async Task PartGoneOutsideDydus_WithoutACopy_IsAFailureThatSaysWhen()
    {
        _parts.Remove(GpuOption.ControllerEmulationOff);

        var outcome = await RunAsync(Changes());

        var entry = Assert.Single(outcome.Entries);
        Assert.Equal(InstallResult.Failed, entry.Result);
        Assert.Contains("next AMD driver install", entry.Message, StringComparison.Ordinal);
        Assert.Equal([new(GpuOption.ControllerEmulationOff, false)], Changes());
    }
}
