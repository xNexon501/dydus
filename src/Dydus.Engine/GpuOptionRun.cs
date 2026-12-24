using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>A chosen option of the graphics card that needed no change, and why.</summary>
public sealed record GpuOptionNote(GpuOption Option, string Reason) : UpdateEvent;

/// <summary>The restore point step is over and the options are being changed; that is not stopped halfway.</summary>
public sealed record GpuOptionsStarted : UpdateEvent;

/// <summary>AMD Software is being installed. WHY an event of its own: it takes a minute or more.</summary>
public sealed record GpuAppInstallStarted : UpdateEvent;

/// <summary>What "Apply" does to one option.</summary>
/// <param name="Apply">True: the option is applied. False: what DYDUŚ changed for it earlier is put back.</param>
public sealed record GpuOptionChange(GpuOption Option, bool Apply);

/// <summary>A part of AMD's package that goes out of Windows.</summary>
/// <param name="InfPath">Its INF, in a folder that holds only this part: taken out of the new package, or the driver store's.</param>
internal sealed record LeftOutPart(AmdPart Part, string InfPath);

/// <summary>
/// The Windows calls of the options. WHY not called directly: what the history says about a change, and what an undo may
/// put back, is pinned by tests that run without Windows.
/// </summary>
/// <param name="Read">A value of a setting; null when it is not there.</param>
/// <param name="Write">Writes a value, or deletes it when the data is null.</param>
/// <param name="FindPart">The driver store folder of an installed part; null when Windows does not have it.</param>
/// <param name="Save">Copies a part of the package into the backup folder of the history entry with this ID.</param>
/// <param name="RemovePart">Takes an installed part and what it leaves behind out of Windows; true when a restart finishes it. Nothing to do when it is not there. Its autostart entry is kept in the backup folder of the entry with this ID.</param>
/// <param name="AddPart">Checks a saved part and gives it back to Windows; true when a restart finishes it.</param>
/// <param name="ServiceStart">The start type of a service; null when it is not there. Null: no service is ever disabled.</param>
/// <param name="MakerValue">The maker's value of a setting, for putting back a change made outside DYDUŚ; null deletes it.</param>
/// <param name="RestoreService">Gives a part's disabled service its INF's start type back; true when a restart finishes it.</param>
/// <param name="RestoreAutostart">Writes a part's autostart entry back from the backup folder.</param>
/// <param name="KeepAutostart">Copies a part's saved autostart entry from one backup folder into another.</param>
/// <param name="HasPhysX">Whether NVIDIA's PhysX is installed.</param>
/// <param name="RemovePhysX">Uninstalls it with its own uninstaller; true when a restart finishes it.</param>
/// <param name="HasBugReportTool">Whether AMD's report window is there.</param>
/// <param name="RemoveBugReportTool">Moves it into the backup folder of the entry with this ID.</param>
/// <param name="RestoreBugReportTool">Puts it back from there.</param>
/// <param name="AddDownloaded">Adds a part from AMD's package that this run downloaded; true when a restart finishes it. Null when it downloaded none.</param>
/// <param name="AppState">Whether AMD Software is there, and who brought it.</param>
/// <param name="RemoveApp">Uninstalls it; true when a restart finishes it.</param>
/// <param name="InstallApp">Installs it from AMD's package that this run has. Null when the run has no package.</param>
internal sealed record GpuOptionCalls(
    Func<IReadOnlyList<Device>> Scan,
    Func<GpuSetting, GpuSettingValue, Device, uint?> Read,
    Action<GpuSetting, GpuSettingValue, Device, uint?> Write,
    Func<string, DeviceActionResult> RestartDevice,
    Func<AmdPart, string?> FindPart,
    Action<string, string> Save,
    Func<AmdPart, string, bool> RemovePart,
    Func<AmdPart, string, bool> AddPart,
    Func<string, int?>? ServiceStart = null,
    Func<GpuSetting, GpuSettingValue, Device, uint?>? MakerValue = null,
    Func<AmdPart, string, bool>? RestoreService = null,
    Action<AmdPart, string>? RestoreAutostart = null,
    Func<bool>? HasPhysX = null,
    Func<bool>? RemovePhysX = null,
    Func<bool>? HasBugReportTool = null,
    Action<string>? RemoveBugReportTool = null,
    Action<string>? RestoreBugReportTool = null,
    Func<AmdPart, bool>? AddDownloaded = null,
    Func<AmdAppState>? AppState = null,
    Func<bool>? RemoveApp = null,
    Func<AmdAppResult>? InstallApp = null,
    Action<AmdPart, string, string>? KeepAutostart = null)
{
    public static readonly GpuOptionCalls Windows = new(
        DeviceScanner.Scan,
        GpuSettingStore.Read,
        GpuSettingStore.Write,
        DeviceActions.Restart,
        AmdParts.Find,
        DriverBackup.Save,
        AmdParts.Remove,
        AmdParts.Add,
        GpuSettingStore.ServiceStart,
        GpuSettingStore.MakerValue,
        AmdParts.RestoreService,
        PartAutostart.Restore,
        PhysX.IsInstalled,
        PhysX.Uninstall,
        AmdBugReportTool.IsInstalled,
        AmdBugReportTool.Remove,
        AmdBugReportTool.Restore,
        AppState: AmdSoftware.Read,
        RemoveApp: AmdSoftware.Uninstall,
        KeepAutostart: PartAutostart.Keep);
}

/// <summary>
/// Applies the chosen options after a graphics driver is in or without any install, each with a history entry of its own,
/// and undoes one later.
/// One that fails is recorded as failed and never fails the driver. Needs an elevated process and the
/// <see cref="RunLock"/> held by the caller.
/// </summary>
public static class GpuOptionRun
{
    /// <summary>
    /// How AMD Software's entry in Explorer's context menu, a package of its own, is removed after an uninstall. Gets the family
    /// name and may throw. Not set (the command line): the entry stays.
    /// </summary>
    public static void UsePackageRemover(Action<string> remove) => AmdSoftware.RemovePackage = remove;

    /// <summary>The source of an entry that no driver package is behind.</summary>
    private const string WithoutDriver = "Advanced options";

    private const string NoAudioDevice = "the card has no HDMI audio device";

    private static readonly HistoryDriver _noDriver = new(null, null, null, null);

    /// <summary>What an option can fail with; each one becomes the entry's message.</summary>
    internal static bool IsExpected(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or System.Security.SecurityException or System.ComponentModel.Win32Exception or PackageVerificationException or InfFormatException;

    /// <summary>
    /// What has to change so that the card is as the ticks say, read from Windows as it is now: the question before
    /// <see cref="RunAsync(GpuDevice, IReadOnlyList{GpuOptionChange}, HistoryFile, UpdateOptions, IProgress{UpdateEvent}?, CancellationToken)"/>
    /// shows it, and that run does just this. PhysX is in it only to be uninstalled: only a driver install brings it.
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The devices could not be read.</exception>
    public static IReadOnlyList<GpuOptionChange> Changes(GpuDevice card, IReadOnlyCollection<GpuOption> chosen, InstallHistory history) =>
        Changes(card, chosen, history, GpuOptionCalls.Windows);

    internal static IReadOnlyList<GpuOptionChange> Changes(GpuDevice card, IReadOnlyCollection<GpuOption> chosen, InstallHistory history, GpuOptionCalls calls)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(chosen);
        ArgumentNullException.ThrowIfNull(history);
        var scan = calls.Scan();
        var now = scan.FirstOrDefault(d => Same(d.InstanceId, card.Device.InstanceId)) ?? card.Device;
        var changes = new List<GpuOptionChange>();
        foreach (var status in GpuOptionStates.Read(card, history, calls, scan))
        {
            var option = status.Option;
            bool apply = chosen.Contains(option);

            // WHY Other is left alone when unticked: a value another program chose is never overwritten silently. Ticked, it
            // is in the question, so the user agrees to it.
            bool differs = status.State switch
            {
                // WHY never with AMD's own setup: DYDUŚ leaves its app alone, so the tick has nothing to do.
                GpuOptionState.On => !apply && status.Note != GpuOptionStateNote.MakersSetup,
                _ when option == GpuOption.PhysX => false,
                GpuOptionState.Off or GpuOptionState.Other => apply,

                // Can't be read: the run says why it failed. Unticked, only a change of DYDUŚ's own is tried.
                _ => apply || DevicesOf(GpuSetting.Of(option), card, now, scan).Any(d => LastChange(history, option, d.InstanceId) is not null),
            };
            if (differs)
            {
                changes.Add(new GpuOptionChange(option, apply));
            }
        }

        return changes;
    }

    /// <summary>
    /// "Apply": changes the options without a driver install, after a restore point. Nothing is changed without one, unless
    /// the user said so. Cancelling works until the first change. Needs an elevated process and the <see cref="RunLock"/>
    /// held by the caller.
    /// </summary>
    /// <param name="changes">What <see cref="Changes(GpuDevice, IReadOnlyCollection{GpuOption}, InstallHistory)"/> found and the user agreed to.</param>
    /// <param name="parts">AMD's package to bring parts back or AMD Software from (<see cref="AmdPartDownload.FindAsync"/>), downloaded first; null when none is needed.</param>
    public static async Task<UpdateOutcome> RunAsync(GpuDevice card, IReadOnlyList<GpuOptionChange> changes, GpuDriverOffer? parts, HistoryFile history, UpdateOptions options, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        if (parts is null)
        {
            return await RunAsync(card, changes, history, options, progress, GpuOptionCalls.Windows, RestorePointCalls.Windows, ct).ConfigureAwait(false);
        }

        var work = SecureDirectory.CreateUnique("work");
        bool stillRuns = false;
        async Task<AmdFetched> FetchAsync()
        {
            bool withApp = changes.Contains(new(GpuOption.AmdSoftware, Apply: true));
            var fetched = await AmdPartDownload.FetchAsync(card, parts, withApp, work.FullName, progress, ct).ConfigureAwait(false);
            return fetched.InstallApp is { } install ? fetched with { InstallApp = InstallerStillRunsException.Watch(install, () => stillRuns = true) } : fetched;
        }

        try
        {
            return await RunAsync(card, changes, history, options, progress, GpuOptionCalls.Windows, RestorePointCalls.Windows, ct, FetchAsync).ConfigureAwait(false);
        }
        finally
        {
            // WHY kept then: the installer still works with its files there.
            if (!stillRuns)
            {
                Updater.DeleteWorkFolder(work, progress);
            }
        }
    }

    internal static async Task<UpdateOutcome> RunAsync(
        GpuDevice card,
        IReadOnlyList<GpuOptionChange> changes,
        HistoryFile history,
        UpdateOptions options,
        IProgress<UpdateEvent>? progress,
        GpuOptionCalls calls,
        RestorePointCalls restorePoint,
        CancellationToken ct,
        Func<Task<AmdFetched>>? fetchParts = null)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(options);
        var entries = new List<HistoryEntry>();
        if (changes.Count == 0)
        {
            return new UpdateOutcome(entries, UpdateStop.Completed);
        }

        void Record(HistoryEntry entry)
        {
            history.Add(entry);
            entries.Add(entry);
            progress?.Report(new EntryRecorded(entries.Count - 1, entry));
        }

        if (fetchParts is not null)
        {
            // WHY before the restore point: the download takes minutes, and a cancelled one must leave nothing behind.
            try
            {
                var fetched = await fetchParts().ConfigureAwait(false);
                calls = calls with { AddDownloaded = fetched.AddPart, InstallApp = fetched.InstallApp };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return new UpdateOutcome(entries, UpdateStop.Cancelled);
            }
            catch (Exception ex)
            {
                // WHY every exception, and only the parts fail: the other changes don't need the package.
                string why = ex is OperationCanceledException ? "the download timed out" : ex.Message;
                calls = calls with { AddDownloaded = _ => throw new IOException(why), InstallApp = () => throw new IOException(why) };
                progress?.Report(new NotGoingIn(0, why));
            }
        }

        // WHY Task.CompletedTask: a download is over by now, so the question about a System Restore that is off may come at once.
        var restore = RunRestorePoint.BeginAsync(restorePoint, options, "graphics card options", Task.CompletedTask, progress, ct);
        try
        {
            var step = await restore.ConfigureAwait(false);
            if (step.Stop is { } stopped)
            {
                return new UpdateOutcome(entries, stopped, step.Result, step.Error);
            }

            if (ct.IsCancellationRequested)
            {
                return new UpdateOutcome(entries, UpdateStop.Cancelled);
            }

            progress?.Report(new GpuOptionsStarted());
            var parts = new List<LeftOutPart>();
            foreach (var part in changes.Where(c => c.Apply).Select(c => AmdPart.Of(c.Option)).OfType<AmdPart>())
            {
                string? folder;
                try
                {
                    folder = calls.FindPart(part);
                }
                catch (Exception ex) when (IsExpected(ex))
                {
                    Record(Entry(history, card.Device, part.Option, [], WithoutDriver, InstallResult.Failed, ex.Message, step.Handle));
                    continue;
                }

                if (folder is not null)
                {
                    parts.Add(new LeftOutPart(part, Path.Combine(folder, part.InfName)));
                }
                else
                {
                    progress?.Report(new GpuOptionNote(part.Option, "that part is not installed"));
                }
            }

            RemoveParts(card.Device, parts, WithoutDriver, history, step.Handle, calls, Record);
            ApplySettings(
                card,
                [.. changes.Where(c => c.Apply).Select(c => c.Option)],
                WithoutDriver,
                restartPending: false,
                history,
                step.Handle,
                calls,
                progress,
                Record,
                takeBack: [.. changes.Where(c => !c.Apply).Select(c => c.Option)]);

            // WHY last: it takes a minute, and its MSI writes the autostart entry of a part that may just have been removed.
            if (changes.Contains(new(GpuOption.AmdSoftware, Apply: true)))
            {
                InstallApp(card.Device, WithoutDriver, history, step.Handle, calls, progress, Record);
            }

            return new UpdateOutcome(entries, UpdateStop.Completed);
        }
        finally
        {
            progress?.Report(new RunEnding());
            if (!await RunRestorePoint.EndAsync(restorePoint, restore).ConfigureAwait(false))
            {
                progress?.Report(new RestorePointNotClosed());
            }
        }
    }

    /// <summary>
    /// Whether a driver of this maker's card still waits for a restart of Windows. WHY asked before "Apply": until then the
    /// settings would go to the driver that is on its way out.
    /// </summary>
    public static bool DriverWaitsForRestart(InstallHistory history, GpuVendor vendor, RunningWindows windows)
    {
        ArgumentNullException.ThrowIfNull(history);
        return history.Entries.Any(e => e.Option is null && VendorOf(e) == vendor && PendingRestart.IsDue(e, windows));
    }

    /// <summary>
    /// Writes the settings the user chose, and takes back what DYDUŚ changed earlier and is no longer chosen. WHY take back:
    /// an option without a tick would otherwise stay on. A value the user changed elsewhere is left alone.
    /// </summary>
    /// <param name="card">The card, as it was found before the install.</param>
    /// <param name="restartPending">Windows has to restart to finish the driver install, so its devices are left alone.</param>
    /// <param name="takeBack">Takes back only these; null takes back every option that is not chosen.</param>
    internal static void ApplySettings(
        GpuDevice card,
        IReadOnlyCollection<GpuOption> chosen,
        string source,
        bool restartPending,
        HistoryFile history,
        RestorePointHandle? point,
        GpuOptionCalls calls,
        IProgress<UpdateEvent>? progress,
        Action<HistoryEntry> record,
        IReadOnlyCollection<GpuOption>? takeBack = null)
    {
        var todo = GpuOptions.For(card.Vendor)

            // Chosen and without a setting or a file of its own: PhysX went in with the driver, AMD's parts were taken out (RemoveParts), AMD Software goes in after this (InstallApp).
            .Where(o => chosen.Contains(o) ? GpuSetting.Of(o) is not null || o == GpuOption.BugReportToolOff : takeBack?.Contains(o) ?? history.Current.Entries.Any(e => OptionOf(e) == o))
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
            var devices = DevicesOf(GpuSetting.Of(option), card, now, scan);
            if (!chosen.Contains(option))
            {
                // WHY only when nobody asked for it: after a driver install it would fail each time, though DYDUŚ's own app is gone.
                if (option == GpuOption.AmdSoftware && takeBack is null && IsMakersApp(calls))
                {
                    progress?.Report(new GpuOptionNote(option, "AMD's own setup has installed it since, so it stays as it is"));
                    continue;
                }

                bool tried = false;
                foreach (var device in devices)
                {
                    if (LastChange(history.Current, option, device.InstanceId) is { } own)
                    {
                        tried = true;
                        record(TakeBack(history, own, option, device, scan, restartPending, calls));
                    }
                }

                // WHY only for a take-back the user asked for: it must not end without a word. After a driver install nobody did.
                if (!tried && takeBack is not null)
                {
                    var restored = RestoreOutside(option, devices, now, scan, history, restartPending, calls);
                    foreach (var entry in restored)
                    {
                        record(entry);
                    }

                    if (restored.Count > 0)
                    {
                        continue;
                    }

                    if (devices.Count == 0 && history.Current.Entries.LastOrDefault(e => OptionOf(e) == option && !HistoryRuns.IsRollback(e)) is { } change)
                    {
                        record(UndoEntry(history, change, InstallResult.Failed, scanError ?? NoAudioDevice));
                    }
                    else
                    {
                        progress?.Report(new GpuOptionNote(option, "already undone"));
                    }
                }

                continue;
            }

            if (option == GpuOption.BugReportToolOff)
            {
                if (RemoveBugReportTool(now, source, history, point, calls) is { } removed)
                {
                    record(removed);
                }
                else
                {
                    progress?.Report(new GpuOptionNote(option, "it is not installed"));
                }

                continue;
            }

            if (devices.Count == 0)
            {
                record(Entry(history, now, option, [], source, InstallResult.Failed, scanError ?? NoAudioDevice, point));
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
    /// Installs AMD Software and records it. Never throws for what Windows answers: that becomes the entry's message. WHY after
    /// the driver and never without it: the app is built for the driver of its own release.
    /// </summary>
    internal static void InstallApp(
        Device card,
        string source,
        HistoryFile history,
        RestorePointHandle? point,
        GpuOptionCalls calls,
        IProgress<UpdateEvent>? progress,
        Action<HistoryEntry> record)
    {
        var (result, message) = (InstallResult.Installed, (string?)null);
        progress?.Report(new GpuAppInstallStarted());
        try
        {
            switch ((calls.InstallApp ?? throw new IOException("AMD's package is not there"))())
            {
                case AmdAppResult.SameIsThere:
                    progress?.Report(new GpuOptionNote(GpuOption.AmdSoftware, "this version is installed already"));
                    return;
                case AmdAppResult.NewerIsThere:
                    progress?.Report(new GpuOptionNote(GpuOption.AmdSoftware, "a newer version is installed, so it stays"));
                    return;
                case AmdAppResult.RestartNeeded:
                    (result, message) = (InstallResult.RebootRequired, Updater.RestartReason);
                    break;
            }
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            (result, message) = (InstallResult.Failed, ex.Message);
        }

        record(Entry(history, AsItIsNow(card, calls), GpuOption.AmdSoftware, [], source, result, message, point));
    }

    private static bool IsMakersApp(GpuOptionCalls calls)
    {
        try
        {
            return calls.AppState?.Invoke() == AmdAppState.MakersSetup;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The uninstall asks again and says what is wrong.
            return false;
        }
    }

    /// <summary>Uninstalls AMD Software when it is there; true when a restart finishes it.</summary>
    private static bool RemoveApp(GpuOptionCalls calls) =>
        calls.AppState?.Invoke() is AmdAppState.Alone or AmdAppState.MakersSetup && (calls.RemoveApp ?? throw new IOException("it can't be uninstalled here"))();

    /// <summary>Null when it is not there, so there is nothing to do.</summary>
    private static HistoryEntry? RemoveBugReportTool(Device card, string source, HistoryFile history, RestorePointHandle? point, GpuOptionCalls calls)
    {
        if (calls.HasBugReportTool?.Invoke() != true)
        {
            return null;
        }

        string id = history.Current.NewId(DateTimeOffset.Now);
        try
        {
            (calls.RemoveBugReportTool ?? throw new IOException("it can't be removed here"))(id);
            return Entry(history, card, GpuOption.BugReportToolOff, [], source, InstallResult.Installed, null, point, id, id);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            // WHY no backup in the entry: the program itself is deleted last, so after a failure it is still there and nothing has to be undone.
            return Entry(history, card, GpuOption.BugReportToolOff, [], source, InstallResult.Failed, ex.Message, point, id: id);
        }
    }

    /// <summary>The card with its name of now. WHY: before the install a card without its maker's driver has only a nameless device.</summary>
    private static Device AsItIsNow(Device card, GpuOptionCalls calls)
    {
        try
        {
            return calls.Scan().FirstOrDefault(d => Same(d.InstanceId, card.InstanceId)) ?? card;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The name from before does too.
            return card;
        }
    }

    /// <summary>
    /// Takes the parts the user does not want out of Windows, where an earlier install put them. A driver install itself
    /// already went without them. WHY saved first: an undo adds the part of this very release. One that can't be saved stays.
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

        card = AsItIsNow(card, calls);
        foreach (var (part, infPath) in parts)
        {
            string id = history.Current.NewId(DateTimeOffset.Now);
            string? backup = null;
            var (result, message) = (InstallResult.Installed, (string?)null);
            try
            {
                calls.Save(Path.GetDirectoryName(infPath)!, id);
                backup = id;

                // WHY: a part that an earlier run took out has no autostart entry any more, and this entry is the one an undo reads.
                if (LastChange(history.Current, part.Option, card.InstanceId)?.BackupFolder is { } earlier)
                {
                    calls.KeepAutostart?.Invoke(part, earlier, id);
                }

                if (calls.RemovePart(part, id))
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
    public static RollbackOutcome Undo(HistoryFile history, HistoryEntry entry) => Undo(history, entry, GpuOptionCalls.Windows, RunningWindows.Now);

    internal static RollbackOutcome Undo(HistoryFile history, HistoryEntry entry, GpuOptionCalls calls, RunningWindows windows)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(entry);
        HistoryEntry undone;

        // WHY checked again: the list the user clicked in may be older than the file.
        if (OptionOf(entry) is not { } option || !CanUndo(history.Current, entry))
        {
            undone = UndoEntry(history, entry, InstallResult.Failed, "this option was changed again later, so only the newest change can be undone");
        }
        else if (GpuSetting.Of(option) is { Place: not GpuSettingPlace.Machine } && VendorOf(entry) is { } vendor && DriverWaitsForRestart(history.Current, vendor, windows))
        {
            // WHY not now: the setting belongs to the driver, and the one that still runs is on its way out.
            undone = UndoEntry(history, entry, InstallResult.Failed, "a graphics driver waits for a restart of Windows, restart first and then undo this");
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
                if (!IsInstalled(part, scan, calls))
                {
                    restart = calls.AddPart(part, applied.BackupFolder ?? throw new IOException("this entry has no saved copy"));
                }

                // WHY also for a part that is back already: a driver install brings the part, but not its autostart entry.
                if (applied.BackupFolder is { } backup)
                {
                    calls.RestoreAutostart?.Invoke(part, backup);
                }
            }
            else if (option == GpuOption.AmdSoftware)
            {
                restart = RemoveApp(calls);
            }
            else if (option == GpuOption.BugReportToolOff)
            {
                (calls.RestoreBugReportTool ?? throw new IOException("it can't be put back here"))(applied.BackupFolder ?? throw new IOException("this entry has no saved copy"));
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

    /// <summary>The source of an entry that put back what another program (or the user) disabled outside DYDUŚ.</summary>
    internal const string OutsideSource = Rollback.SourcePrefix + "a change made outside DYDUŚ";

    /// <summary>The source of an entry that uninstalled PhysX. WHY not <see cref="OutsideSource"/>: an install by DYDUŚ may have brought it.</summary>
    internal const string PhysXSource = Rollback.SourcePrefix + "PhysX that came with a driver";

    /// <summary>The source of an entry that uninstalled an AMD Software DYDUŚ did not install.</summary>
    internal const string AppSource = Rollback.SourcePrefix + "AMD Software installed outside DYDUŚ";

    /// <summary>
    /// Puts back what was disabled outside DYDUŚ, so that an unticked option is as the maker ships it: a setting gets the
    /// maker's value (<see cref="GpuOptionCalls.MakerValue"/>), a part's disabled service its INF's start type. Each change
    /// gets an entry like an undo. PhysX and an AMD Software that no entry of its own put in are uninstalled the same way. Empty when nothing of the option is in effect.
    /// </summary>
    private static List<HistoryEntry> RestoreOutside(GpuOption option, IReadOnlyList<Device> devices, Device card, IReadOnlyList<Device> scan, HistoryFile history, bool restartPending, GpuOptionCalls calls)
    {
        HistoryEntry Done(Device device, IReadOnlyList<HistoryValue> values, InstallResult result, string? message) =>
            Entry(history, device, option, values, OutsideSource, result, message, null);
        var entries = new List<HistoryEntry>();
        if (option == GpuOption.PhysX)
        {
            try
            {
                if (calls.HasPhysX?.Invoke() == true)
                {
                    bool restart = (calls.RemovePhysX ?? throw new IOException("PhysX can't be uninstalled here"))();
                    entries.Add(Done(card, [], InstallResult.RolledBack, restart ? Updater.RestartReason : null) with { Source = PhysXSource });
                }
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                entries.Add(Done(card, [], InstallResult.Failed, ex.Message) with { Source = PhysXSource });
            }

            return entries;
        }

        if (option == GpuOption.AmdSoftware)
        {
            try
            {
                if (calls.AppState?.Invoke() is AmdAppState.Alone or AmdAppState.MakersSetup)
                {
                    entries.Add(Done(card, [], InstallResult.RolledBack, RemoveApp(calls) ? Updater.RestartReason : null) with { Source = AppSource });
                }
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                entries.Add(Done(card, [], InstallResult.Failed, ex.Message) with { Source = AppSource });
            }

            return entries;
        }

        if (AmdPart.Of(option) is { } part)
        {
            try
            {
                if (calls.FindPart(part) is not { } folder)
                {
                    if (calls.AddDownloaded is { } add)
                    {
                        entries.Add(Done(card, [], InstallResult.RolledBack, add(part) ? Updater.RestartReason : null));
                        return entries;
                    }

                    entries.Add(Done(card, [], InstallResult.Failed, "the part's package is not in Windows and DYDUŚ has no copy of it; it comes back with the next AMD driver install"));
                }
                else if (part.Service is { } service && calls.ServiceStart?.Invoke(service) == ServiceDisabled)
                {
                    bool restart = (calls.RestoreService ?? throw new IOException("its service can't be changed here"))(part, folder);
                    entries.Add(Done(card, [], InstallResult.RolledBack, restart ? Updater.RestartReason : null));
                }
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                entries.Add(Done(card, [], InstallResult.Failed, ex.Message));
            }

            return entries;
        }

        if (GpuSetting.Of(option) is not { } setting)
        {
            return entries;
        }

        foreach (var device in devices)
        {
            try
            {
                if (setting.Values.Any(v => calls.Read(setting, v, device) != v.Value))
                {
                    continue;
                }

                var maker = calls.MakerValue ?? throw new IOException("the maker's value is not known here");
                var values = setting.Values.Select(v => new HistoryValue(v.Name, maker(setting, v, device), v.Value)).ToList();

                // WHY through TakeBack: the same checks and restarts as an undo of DYDUŚ's own change.
                var outside = Done(device, values, InstallResult.Installed, null);
                entries.Add(TakeBack(history, outside, option, device, scan, restartPending, calls) with { Source = OutsideSource });
            }
            catch (Exception ex) when (IsExpected(ex))
            {
                entries.Add(Done(device, [], InstallResult.Failed, ex.Message) with { Source = OutsideSource });
            }
        }

        return entries;
    }

    private const int ServiceDisabled = 4;

    /// <summary>The part is there and works. WHY the package too: a removed part's device can stay listed until the restart.</summary>
    private static bool IsInstalled(AmdPart part, IReadOnlyList<Device> scan, GpuOptionCalls calls) =>
        scan.Any(d => d.HardwareIds.Contains(part.HardwareId, StringComparer.OrdinalIgnoreCase) && d.Driver is not null) && calls.FindPart(part) is not null;

    /// <summary>The devices a setting is written for: the card, or its HDMI audio devices.</summary>
    internal static IReadOnlyList<Device> DevicesOf(GpuSetting? setting, GpuDevice card, Device now, IReadOnlyList<Device> scan) =>
        setting?.Place == GpuSettingPlace.AudioDriver ? GpuPackageComponents.AudioOf(card with { Device = now }, scan) : [now];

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
    internal static List<HistoryValue> Own(GpuSetting setting, HistoryEntry applied) =>
        [.. (applied.Option?.Values ?? []).Where(c => setting.Values.Any(v => v.Name == c.Name))];

    /// <summary>The entry of the option's newest change when it is in effect, or null when it was never applied or was undone.</summary>
    internal static HistoryEntry? LastChange(InstallHistory history, GpuOption option, string deviceId)
    {
        // WHY any device for a setting of the whole PC: another card's update may have written it. AMD's parts are there once
        // for all its cards too, and so are its report window and its app.
        bool everywhere = GpuSetting.Of(option)?.Place == GpuSettingPlace.Machine || AmdPart.Of(option) is not null || option is GpuOption.BugReportToolOff or GpuOption.AmdSoftware;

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

    internal static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
