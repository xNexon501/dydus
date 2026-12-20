using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine.Tests;

/// <summary>What the advanced options of a graphics card change, what the history says about it, and what an undo puts back.</summary>
public sealed class GpuOptionRunTests : IDisposable
{
    private const string CardId = @"PCI\VEN_1002&DEV_73BF\6&1&0";
    private const string AudioId = @"HDAUDIO\FUNC_01&VEN_1002&DEV_AA01\7&1";

    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;
    private readonly HistoryFile _history;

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
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>What AMD's INF writes when the audio driver is installed.</summary>
    private void ResetAudio() => (_values[$"{AudioId}|ConservationIdleTime"], _values[$"{AudioId}|PerformanceIdleTime"]) = (10, 10);

    private static string Key(GpuSetting s, GpuSettingValue v, Device d) => s.Place == GpuSettingPlace.Machine ? $"PC|{v.Name}" : $"{d.InstanceId}|{v.Name}";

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
        (folder, id) => _calls.Add($"save {Path.GetFileName(folder)} {id == _history.Current.NewId(DateTimeOffset.Now)}"),
        part =>
        {
            _calls.Add($"remove {part.InfName}");
            return _remove(part);
        },
        (part, backup) =>
        {
            _calls.Add($"add {part.InfName} from {backup}");
            return _addNeedsRestart;
        });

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

    private RollbackOutcome Undo(HistoryEntry entry) => GpuOptionRun.Undo(_history, entry, Calls());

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

    private static LeftOutPart Part(GpuOption option) => new(AmdPart.Of(option)!, Path.Combine("C:", "x", "part", AmdPart.Of(option)!.InfName));

    private void RemoveParts(params GpuOption[] options) =>
        GpuOptionRun.RemoveParts(_devices[0], [.. options.Select(Part)], "Driver 1", _history, null, Calls(), Record);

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
        _devices.Add(new Device { InstanceId = @"ROOT\AMDLOG\0000", HardwareIds = [@"ROOT\AMDLOG"], Driver = new InstalledDriver { Version = "1" } });

        Apply();

        Assert.Empty(_calls);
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
        _devices.Add(new Device { InstanceId = @"ROOT\AMDLOG\0000", HardwareIds = [@"ROOT\AMDLOG"], Driver = new InstalledDriver { Version = "1" } });
        Assert.True(Undo(_recorded[0]).Succeeded);
        Assert.Empty(_calls);

        _devices.RemoveAt(_devices.Count - 1);
        RemoveParts(GpuOption.CrashDefenderOff);
        _calls.Clear();
        _addNeedsRestart = true;
        Assert.True(Undo(_recorded[^1]) is { Succeeded: true, RebootRequired: true });
        Assert.Equal([$"add amdfendr.inf from {_recorded[^1].BackupFolder}"], _calls);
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
}
