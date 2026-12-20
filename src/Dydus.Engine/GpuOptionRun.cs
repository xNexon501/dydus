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
/// <param name="AddPart">Checks a saved part and gives it back to Windows; true when a restart finishes it.</param>
internal sealed record GpuOptionCalls(
    Func<IReadOnlyList<Device>> Scan,
    Func<GpuSetting, GpuSettingValue, Device, uint?> Read,
    Action<GpuSetting, GpuSettingValue, Device, uint?> Write,
    Func<string, DeviceActionResult> RestartDevice,
    Action<string, string> Save,
    Func<AmdPart, bool> RemovePart,
    Func<AmdPart, string, bool> AddPart)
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
    /// Writes the settings the user chose, and takes back what DYDUŚ changed earlier and is no longer chosen. WHY take back:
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
        var todo = GpuOptions.For(card.Vendor)

            // Chosen and without a setting: PhysX went in with the driver, AMD's parts were taken out (RemoveParts).
            .Where(o => chosen.Contains(o) ? GpuSetting.Of(o) is not null : history.Current.Entries.Any(e => OptionOf(e) == o))
            .ToList();
        if (todo.Count == 0)
        {
            return;
        }

        IReadOnlyList<Device> scan;
        string? scanError = null;
        try
        {
            scan = calls.Scan();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            (scan, scanError) = ([], ex.Message);
        }

        var now = scan.FirstOrDefault(d => Same(d.InstanceId, card.Device.InstanceId)) ?? card.Device;
        foreach (var option in todo)
        {
            bool audio = GpuSetting.Of(option)?.Place == GpuSettingPlace.AudioDriver;
            var devices = audio ? GpuPackageComponents.AudioOf(card with { Device = now }, scan) : [now];
            if (!chosen.Contains(option))
            {
                foreach (var device in devices)
                {
                    if (LastChange(history.Current, option, device.InstanceId) is { } own)
                    {
                        record(TakeBack(history, own, option, device, scan, restartPending, calls));
                    }
                }

                continue;
            }

            if (devices.Count == 0)
            {
                record(Entry(history, now, option, [], source, InstallResult.Failed, scanError ?? "the card has no HDMI audio device", point));
            }

            foreach (var device in devices)
            {
                if (Apply(GpuSetting.Of(option)!, device, source, restartPending, history, point, calls) is { } entry)
                {
                    record(entry);
                }
                else
                {
                    progress?.Report(new GpuOptionNote(option, "already set"));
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
        if (parts.Count == 0)
        {
            return;
        }

        try
        {
            // WHY read again: before the install a card without its maker's driver has only a nameless device.
            card = calls.Scan().FirstOrDefault(d => Same(d.InstanceId, card.InstanceId)) ?? card;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The name from before does too.
        }

        foreach (var (part, infPath) in parts)
        {
            string id = history.Current.NewId(DateTimeOffset.Now);
            string? backup = null;
            var (result, message) = (InstallResult.Installed, (string?)null);
            try
            {
                calls.Save(Path.GetDirectoryName(infPath)!, id);
                backup = id;
                if (calls.RemovePart(part))
                {
                    (result, message) = (InstallResult.RebootRequired, Updater.RestartReason);
                }
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                (result, message) = (InstallResult.Failed, ex.Message);
            }

            // WHY outside the try: a history that can't be saved is no failure of the option.
            record(Entry(history, card, part.Option, [], source, result, message, point, backup, id));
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

    /// <summary>The maker of the card an option's entry is about, from its card's or audio device's hardware ID.</summary>
    public static GpuVendor? VendorOf(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.MatchedId.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase) ? GpuVendor.Nvidia
            : entry.MatchedId.Contains("VEN_1002", StringComparison.OrdinalIgnoreCase) ? GpuVendor.Amd
            : null;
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

        // WHY checked again: the list the user clicked in may be older than the file.
        if (OptionOf(entry) is not { } option || !CanUndo(history.Current, entry))
        {
            undone = UndoEntry(history, entry, InstallResult.Failed, "this option was changed again later, so only the newest change can be undone");
        }
        else
        {
            try
            {
                var scan = calls.Scan();
                var device = scan.FirstOrDefault(d => Same(d.InstanceId, entry.DeviceInstanceId));

                // WHY still possible without the card: a setting of the whole PC, or a part Windows makes the device for itself.
                undone = device is null && GpuSetting.Of(option) is { Place: not GpuSettingPlace.Machine }
                    ? UndoEntry(history, entry, InstallResult.Failed, "the device is not present")
                    : TakeBack(history, entry, option, device ?? new Device { InstanceId = entry.DeviceInstanceId }, scan, restartPending: false, calls);
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                undone = UndoEntry(history, entry, InstallResult.Failed, ex.Message);
            }
        }

        history.Add(undone);
        return new RollbackOutcome(undone, undone.Message == Updater.RestartReason);
    }

    /// <summary>
    /// Puts back what is still as the option left it. WHY also "undone" when nothing is: a driver install, the user or
    /// another program already changed it, so the option is off, and an "Undo" that can only fail would stay in the history.
    /// </summary>
    private static HistoryEntry TakeBack(HistoryFile history, HistoryEntry applied, GpuOption option, Device device, IReadOnlyList<Device> scan, bool restartPending, GpuOptionCalls calls)
    {
        try
        {
            bool restart = false;
            if (AmdPart.Of(option) is { } part)
            {
                if (!scan.Any(d => d.HardwareIds.Contains(part.HardwareId, StringComparer.OrdinalIgnoreCase) && d.Driver is not null))
                {
                    restart = calls.AddPart(part, applied.BackupFolder ?? throw new IOException("this entry has no saved copy"));
                }
            }
            else if (GpuSetting.Of(option) is { } setting)
            {
                // WHY each value on its own: one that failed or was changed must not keep the others from going back.
                var still = Own(setting, applied).Where(c => calls.Read(setting, ValueOf(setting, c), device) == c.New).ToList();
                if (still.Count > 0)
                {
                    WriteAll(setting, device, still, c => c.Old, calls);
                    restart = NeedsRestart(setting, device, restartPending, calls);
                }
            }

            return UndoEntry(history, applied, InstallResult.RolledBack, restart ? Updater.RestartReason : null);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return UndoEntry(history, applied, InstallResult.Failed, ex.Message);
        }
    }

    /// <summary>Null when nothing had to change.</summary>
    private static HistoryEntry? Apply(GpuSetting setting, Device device, string source, bool restartPending, HistoryFile history, RestorePointHandle? point, GpuOptionCalls calls)
    {
        HistoryEntry Failed(string message) => Entry(history, device, setting.Option, [], source, InstallResult.Failed, message, point);
        if (restartPending && setting.Place == GpuSettingPlace.NvidiaTool)
        {
            // WHY not with the tool that is there: it belongs to the driver that is on its way out.
            return Failed("the new driver works only after a restart, so this was left for the next driver install");
        }

        List<HistoryValue> changes;
        try
        {
            changes = [.. setting.Values.Select(v => new HistoryValue(v.Name, calls.Read(setting, v, device), v.Value)).Where(c => c.Old != c.New)];
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Failed(ex.Message);
        }

        if (changes.Count == 0)
        {
            return null;
        }

        try
        {
            WriteAll(setting, device, changes, c => c.New, calls);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Failed(ex.Message + PutBack(setting, device, changes, calls));
        }

        // WHY the earlier change's other values too: only the newest entry can be undone, and they are still DYDUŚ's.
        var kept = LastChange(history.Current, setting.Option, device.InstanceId) is { } earlier
            ? Own(setting, earlier).Where(o => !changes.Any(c => c.Name == o.Name))
            : [];
        bool restart = NeedsRestart(setting, device, restartPending, calls);
        return Entry(history, device, setting.Option, [.. changes, .. kept], source, restart ? InstallResult.RebootRequired : InstallResult.Installed, restart ? Updater.RestartReason : null, point);
    }

    /// <summary>Writes the values and reads them back. WHY: only a value that is really there may be called done.</summary>
    private static void WriteAll(GpuSetting setting, Device device, IReadOnlyList<HistoryValue> changes, Func<HistoryValue, uint?> data, GpuOptionCalls calls)
    {
        foreach (var change in changes)
        {
            var value = ValueOf(setting, change);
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

    private static GpuSettingValue ValueOf(GpuSetting setting, HistoryValue change) => setting.Values.First(v => v.Name == change.Name);

    /// <summary>The entry's values that belong to the option. WHY: the history file never decides which value is written.</summary>
    private static List<HistoryValue> Own(GpuSetting setting, HistoryEntry applied) =>
        [.. (applied.Option?.Values ?? []).Where(c => setting.Values.Any(v => v.Name == c.Name))];

    /// <summary>The entry of the option's newest change when it is in effect, or null when it was never applied or was undone.</summary>
    private static HistoryEntry? LastChange(InstallHistory history, GpuOption option, string deviceId)
    {
        // WHY any device for a setting of the whole PC: another card's update may have written it.
        bool everywhere = GpuSetting.Of(option)?.Place == GpuSettingPlace.Machine;

        // WHY a failed removal of a part counts: its device can be gone already, and the saved copy is the way back.
        var last = history.Entries.LastOrDefault(e => OptionOf(e) == option
            && (everywhere || Same(e.DeviceInstanceId, deviceId))
            && (e.Result is InstallResult.Installed or InstallResult.RebootRequired or InstallResult.RolledBack || e.BackupFolder is not null));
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
