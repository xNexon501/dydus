using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>A chosen option of the graphics card that needed no change, and why.</summary>
public sealed record GpuOptionNote(GpuOption Option, string Reason) : UpdateEvent;

/// <summary>A part of AMD's package that was taken out before the install.</summary>
/// <param name="InfPath">Its INF, in an admin-only folder that holds only this part.</param>
internal sealed record LeftOutPart(AmdPart Part, string InfPath);

/// <summary>
/// The Windows calls of the options. WHY not called directly: what the history says about a change, and what an undo may
/// put back, is pinned by tests that run without Windows.
/// </summary>
/// <param name="Read">A value of a setting; null when it is not there.</param>
/// <param name="Write">Writes a value, or deletes it when the data is null.</param>
/// <param name="Save">Copies a part of the package into the backup folder of the history entry with this ID.</param>
/// <param name="RemovePart">Takes an installed part out of Windows; true when a restart finishes it. Nothing to do when it is not there.</param>
/// <param name="AddPart">Checks a saved part and gives it back to Windows.</param>
internal sealed record GpuOptionCalls(
    Func<IReadOnlyList<Device>> Scan,
    Func<GpuSetting, GpuSettingValue, Device, uint?> Read,
    Action<GpuSetting, GpuSettingValue, Device, uint?> Write,
    Func<string, DeviceActionResult> RestartDevice,
    Action<string, string> Save,
    Func<AmdPart, bool> RemovePart,
    Action<AmdPart, string> AddPart)
{
    public static readonly GpuOptionCalls Windows = new(
        DeviceScanner.Scan,
        GpuSettingStore.Read,
        GpuSettingStore.Write,
        DeviceActions.Restart,
        DriverBackup.Save,
        AmdParts.Remove,
        AmdParts.Add);
}

/// <summary>
/// Applies the chosen options after a graphics driver is in, each with a history entry of its own, and undoes one later.
/// One that fails is recorded as failed and never fails the driver. Needs an elevated process and the
/// <see cref="RunLock"/> held by the caller.
/// </summary>
public static class GpuOptionRun
{
    private static readonly HistoryDriver _noDriver = new(null, null, null, null);

    /// <summary>What an option can fail with; each one becomes the entry's message.</summary>
    private static bool IsExpected(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or System.Security.SecurityException or System.ComponentModel.Win32Exception or PackageVerificationException or InfFormatException;

    /// <summary>
    /// Writes the settings the user chose, and takes back those DYDUŚ wrote earlier that are no longer chosen. WHY take back:
    /// an option without a tick would otherwise stay on. A value the user changed elsewhere is left alone.
    /// </summary>
    /// <param name="card">The card, as it was found before the install.</param>
    /// <param name="restartPending">Windows has to restart to finish the driver install, so its devices are left alone.</param>
    internal static void ApplySettings(
        GpuDevice card,
        IReadOnlyCollection<GpuOption> chosen,
        string source,
        bool restartPending,
        HistoryFile history,
        RestorePointHandle? point,
        GpuOptionCalls calls,
        IProgress<UpdateEvent>? progress,
        Action<HistoryEntry> record)
    {
        IReadOnlyList<Device>? scan = null;
        foreach (var option in GpuOptions.For(card.Vendor))
        {
            if (GpuSetting.Of(option) is not { } setting)
            {
                continue;
            }

            bool wanted = chosen.Contains(option);
            try
            {
                scan ??= calls.Scan();
                var now = scan.FirstOrDefault(d => Same(d.InstanceId, card.Device.InstanceId)) ?? card.Device;
                var devices = setting.Place == GpuSettingPlace.AudioDriver ? GpuPackageComponents.AudioOf(card with { Device = now }, scan) : [now];
                if (devices.Count == 0 && wanted)
                {
                    throw new IOException("the card has no HDMI audio device");
                }

                foreach (var device in devices)
                {
                    if (wanted)
                    {
                        Apply(setting, device, source, restartPending, history, point, calls, progress, record);
                    }
                    else if (LastChange(history.Current, option, device.InstanceId) is { } own && IsStillSet(setting, own, device, calls))
                    {
                        record(UndoSetting(setting, own, device, restartPending, history, calls));
                    }
                }
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                if (wanted)
                {
                    record(Entry(history, card.Device, option, [], source, InstallResult.Failed, ex.Message, point));
                }
                else
                {
                    progress?.Report(new GpuOptionNote(option, $"could not be taken back: {ex.Message}"));
                }
            }
        }
    }

    /// <summary>
    /// Takes the parts the user does not want out of Windows, where an earlier install put them. The install itself already
    /// went without them. WHY saved first: an undo adds the part of this very release.
    /// </summary>
    internal static void RemoveParts(
        Device card,
        IReadOnlyList<LeftOutPart> parts,
        string source,
        HistoryFile history,
        RestorePointHandle? point,
        GpuOptionCalls calls,
        Action<HistoryEntry> record)
    {
        foreach (var (part, infPath) in parts)
        {
            string id = history.Current.NewId(DateTimeOffset.Now);
            string? backup = null;
            try
            {
                calls.Save(Path.GetDirectoryName(infPath)!, id);
                backup = id;
                bool restart = calls.RemovePart(part);
                record(Entry(history, card, part.Option, [], source, restart ? InstallResult.RebootRequired : InstallResult.Installed, restart ? Updater.RestartReason : null, point, backup, id));
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                record(Entry(history, card, part.Option, [], source, InstallResult.Failed, ex.Message, point, backup, id));
            }
        }
    }

    /// <summary>Whether the entry is an applied option that can be taken back: the newest change of that option.</summary>
    public static bool CanUndo(InstallHistory history, HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(entry);
        return OptionOf(entry) is { } option && LastChange(history, option, entry.DeviceInstanceId)?.Id == entry.Id;
    }

    /// <summary>The option an entry is about; null for a driver, or for an option this version does not know.</summary>
    public static GpuOption? OptionOf(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return Enum.TryParse<GpuOption>(entry.Option?.Option, out var option) && Enum.IsDefined(option) ? option : null;
    }

    /// <summary>
    /// Puts back what an option changed, and records it. Never throws for what Windows answers: that becomes the entry's
    /// message.
    /// </summary>
    public static RollbackOutcome Undo(HistoryFile history, HistoryEntry entry) => Undo(history, entry, GpuOptionCalls.Windows);

    internal static RollbackOutcome Undo(HistoryFile history, HistoryEntry entry, GpuOptionCalls calls)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(entry);
        HistoryEntry undone;
        try
        {
            undone = Undone(history, entry, calls);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            undone = UndoEntry(history, entry, InstallResult.Failed, ex.Message);
        }

        history.Add(undone);
        return new RollbackOutcome(undone, undone.Message == Updater.RestartReason);
    }

    private static HistoryEntry Undone(HistoryFile history, HistoryEntry entry, GpuOptionCalls calls)
    {
        // WHY checked again: the list the user clicked in may be older than the file.
        if (OptionOf(entry) is not { } option || !CanUndo(history.Current, entry))
        {
            return UndoEntry(history, entry, InstallResult.Failed, "this option was changed again later, so only the newest change can be undone");
        }

        if (AmdPart.Of(option) is { } part)
        {
            if (calls.Scan().Any(d => d.HardwareIds.Contains(part.HardwareId, StringComparer.OrdinalIgnoreCase) && d.Driver is not null))
            {
                return UndoEntry(history, entry, InstallResult.Failed, "nothing to undo, a later driver install already brought it back");
            }

            calls.AddPart(part, entry.BackupFolder ?? throw new IOException("this entry has no saved copy"));
            return UndoEntry(history, entry, InstallResult.RolledBack, null);
        }

        if (GpuSetting.Of(option) is not { } setting)
        {
            return UndoEntry(history, entry, InstallResult.Failed, "this option can't be undone here");
        }

        var device = calls.Scan().FirstOrDefault(d => Same(d.InstanceId, entry.DeviceInstanceId));

        // WHY still possible without the device: the value is one for the whole PC, and the card may be gone for good.
        if (device is null && setting.Place == GpuSettingPlace.Machine)
        {
            device = new Device { InstanceId = entry.DeviceInstanceId };
        }

        return device is null ? UndoEntry(history, entry, InstallResult.Failed, "the device is not present")
            : IsStillSet(setting, entry, device, calls) ? UndoSetting(setting, entry, device, restartPending: false, history, calls)
            : UndoEntry(history, entry, InstallResult.Failed, "nothing to undo, the setting was changed outside DYDUŚ or by a later driver install");
    }

    private static void Apply(
        GpuSetting setting,
        Device device,
        string source,
        bool restartPending,
        HistoryFile history,
        RestorePointHandle? point,
        GpuOptionCalls calls,
        IProgress<UpdateEvent>? progress,
        Action<HistoryEntry> record)
    {
        var changes = setting.Values
            .Select(v => new HistoryValue(v.Name, calls.Read(setting, v, device), v.Value))
            .Where(c => c.Old != c.New)
            .ToList();
        if (changes.Count == 0)
        {
            progress?.Report(new GpuOptionNote(setting.Option, "already set"));
            return;
        }

        try
        {
            WriteAll(setting, device, changes, c => c.New, calls);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            record(Entry(history, device, setting.Option, [], source, InstallResult.Failed, ex.Message + PutBack(setting, device, changes, calls), point));
            return;
        }

        bool restart = NeedsRestart(setting, device, restartPending, calls);
        record(Entry(history, device, setting.Option, changes, source, restart ? InstallResult.RebootRequired : InstallResult.Installed, restart ? Updater.RestartReason : null, point));
    }

    private static HistoryEntry UndoSetting(GpuSetting setting, HistoryEntry applied, Device device, bool restartPending, HistoryFile history, GpuOptionCalls calls)
    {
        WriteAll(setting, device, Own(setting, applied), c => c.Old, calls);
        return UndoEntry(history, applied, InstallResult.RolledBack, NeedsRestart(setting, device, restartPending, calls) ? Updater.RestartReason : null);
    }

    /// <summary>Writes the values and reads them back. WHY: only a value that is really there may be called done.</summary>
    private static void WriteAll(GpuSetting setting, Device device, IReadOnlyList<HistoryValue> changes, Func<HistoryValue, uint?> data, GpuOptionCalls calls)
    {
        foreach (var change in changes)
        {
            var value = setting.Values.First(v => v.Name == change.Name);
            calls.Write(setting, value, device, data(change));
            if (calls.Read(setting, value, device) != data(change))
            {
                throw new IOException($"{change.Name} did not change");
            }
        }
    }

    /// <summary>After a change that stopped halfway: the old values again. Returns what to add to the message.</summary>
    private static string PutBack(GpuSetting setting, Device device, IReadOnlyList<HistoryValue> changes, GpuOptionCalls calls)
    {
        try
        {
            WriteAll(setting, device, changes, c => c.Old, calls);
            return "";
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return $"; the previous values could not be put back: {ex.Message}";
        }
    }

    /// <summary>The audio driver reads its values when its device starts, so the device is restarted; Windows only when that fails.</summary>
    private static bool NeedsRestart(GpuSetting setting, Device device, bool restartPending, GpuOptionCalls calls)
    {
        if (setting.Place != GpuSettingPlace.AudioDriver)
        {
            return setting.NeedsWindowsRestart;
        }

        return restartPending || calls.RestartDevice(device.InstanceId) is not { Succeeded: true, RebootRequired: false };
    }

    private static bool IsStillSet(GpuSetting setting, HistoryEntry applied, Device device, GpuOptionCalls calls)
    {
        var own = Own(setting, applied);
        return own.Count > 0 && own.All(c => calls.Read(setting, setting.Values.First(v => v.Name == c.Name), device) == c.New);
    }

    /// <summary>The entry's values that belong to the option. WHY: the history file never decides which value is written.</summary>
    private static List<HistoryValue> Own(GpuSetting setting, HistoryEntry applied) =>
        [.. (applied.Option?.Values ?? []).Where(c => setting.Values.Any(v => v.Name == c.Name))];

    /// <summary>The entry of the option's newest change when it is in effect, or null when it was never applied or was undone.</summary>
    private static HistoryEntry? LastChange(InstallHistory history, GpuOption option, string deviceId)
    {
        // WHY any device for a setting of the whole PC: another card's update may have written it.
        bool everywhere = GpuSetting.Of(option)?.Place == GpuSettingPlace.Machine;
        var last = history.Entries.LastOrDefault(e => OptionOf(e) == option
            && (everywhere || Same(e.DeviceInstanceId, deviceId))
            && e.Result is InstallResult.Installed or InstallResult.RebootRequired or InstallResult.RolledBack);
        return last is { Result: not InstallResult.RolledBack } ? last : null;
    }

    private static HistoryEntry Entry(
        HistoryFile history,
        Device device,
        GpuOption option,
        IReadOnlyList<HistoryValue> values,
        string source,
        InstallResult result,
        string? message,
        RestorePointHandle? point,
        string? backup = null,
        string? id = null) => new(
            id ?? history.Current.NewId(DateTimeOffset.Now),
            DateTimeOffset.Now,
            device.InstanceId,
            device.DisplayName,
            device.HardwareIds.Count > 0 ? device.HardwareIds[0] : device.InstanceId,
            _noDriver,
            _noDriver,
            backup,
            source,
            result,
            message,
            point?.SequenceNumber,
            Option: new HistoryOption(option.ToString(), values));

    /// <summary>The same kind of entry a driver's rollback writes, so the history shows both alike.</summary>
    private static HistoryEntry UndoEntry(HistoryFile history, HistoryEntry applied, InstallResult result, string? message) => applied with
    {
        Id = history.Current.NewId(DateTimeOffset.Now),
        Time = DateTimeOffset.Now,
        BackupFolder = null,
        Source = Rollback.SourcePrefix + applied.Id,
        Result = result,
        Message = message,
        RestorePoint = null,
        Run = null,
    };

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
