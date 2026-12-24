using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Settings;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>A checked rollback, ready to install after the user confirms.</summary>
/// <param name="OldVersion">
/// The version that goes in. For a driver that ships with Windows, the one Windows has now: Windows updates replace it
/// with a newer one, so the version the device had may be gone.
/// </param>
/// <param name="RevocationChecked">
/// False when the old driver's signature passed without a certificate revocation check, because the revocation
/// servers could not be reached (e.g. the network is down). The caller tells the user.
/// </param>
public sealed record RollbackPlan(HistoryEntry Entry, string InfPath, DriverVersion OldVersion, bool RevocationChecked = true);

/// <param name="InvalidRequest">The entry doesn't exist or can't be rolled back (as opposed to a backup that failed a check).</param>
public sealed record RollbackProblem(string Message, bool InvalidRequest);

public sealed record RollbackOutcome(HistoryEntry Entry, bool RebootRequired)
{
    public bool Succeeded => Entry.Result == InstallResult.RolledBack;

    /// <summary>The old driver is back, but something else went wrong (a disabled device is enabled now).</summary>
    public string? Warning { get; init; }

    /// <summary>What Windows wrote in its own install log when the old driver did not go in, see <see cref="WindowsLogged"/>.</summary>
    public string? WindowsLog { get; init; }

    /// <summary>The entries of other devices that Windows put the old driver on as well, see <see cref="Rollback.AlsoPutBack"/>.</summary>
    public IReadOnlyList<HistoryEntry> Others { get; init; } = [];
}

/// <summary>
/// Puts back the driver an update replaced, on that one device; Windows takes others along that share it. The only place an
/// older version is installed on purpose. Needs an elevated process and the <see cref="RunLock"/> held by the caller.
/// </summary>
public static class Rollback
{
    /// <summary>Start of <see cref="HistoryEntry.Source"/> in an entry a rollback wrote; the rolled-back entry's ID follows.</summary>
    public const string SourcePrefix = "rollback of ";

    /// <summary>
    /// Which entries can be rolled back: ones that installed a driver over an older one, and only the newest driver
    /// change on that device. WHY newest only: rolling back an older entry would skip every later update on the
    /// device (v1 -> v2 -> v3, rolling back the first puts v1 back). An entry already rolled back has a newer change.
    /// Entries about an add-on don't count: they left the driver alone.
    /// </summary>
    public static bool CanRollBack(InstallHistory history, HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(entry);
        return ReplacedOlderDriver(entry) && NewerChange(history, entry) is null;
    }

    /// <summary>The first entry after <paramref name="entry"/> that changed the driver on the same device, or null.</summary>
    public static HistoryEntry? NewerChange(InstallHistory history, HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(entry);
        bool after = false;
        foreach (var e in history.Entries)
        {
            if (after
                && e.IsDriver
                && string.Equals(e.DeviceInstanceId, entry.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)
                && e.Result is InstallResult.Installed or InstallResult.RebootRequired or InstallResult.RolledBack)
            {
                return e;
            }

            after |= e.Id == entry.Id;
        }

        return null;
    }

    /// <summary>
    /// Why the device as it is now doesn't allow rolling back <paramref name="entry"/>, or null when it runs the
    /// entry's new driver. WHY: the driver may have changed outside DYDUŚ (Windows Update, a vendor installer);
    /// putting the old one back would then replace a driver the history knows nothing about.
    /// </summary>
    public static RollbackProblem? DeviceStateProblem(HistoryEntry entry, bool present, string? currentVersion)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!present)
        {
            return new RollbackProblem("the device is not present.", false);
        }

        var current = DriverVersion.ParseOrNull(currentVersion);
        if (current is not null && current == DriverVersion.ParseOrNull(entry.New.Version))
        {
            return null;
        }

        if (entry.Result == InstallResult.RebootRequired && current is not null && current == DriverVersion.ParseOrNull(entry.Old.Version))
        {
            return new RollbackProblem("this update is not active yet. Restart Windows first.", true);
        }

        // WHY: a GPU vendor package whose driver only becomes active after a restart is recorded without a new
        // version, since Windows' 4-part version of the new driver is not known before the restart. After the restart
        // any driver newer than the one replaced is taken as this update's.
        if (entry.Result == InstallResult.RebootRequired
            && entry.New.Version is null
            && current is not null
            && DriverVersion.ParseOrNull(entry.Old.Version) is { } replaced
            && current > replaced)
        {
            return null;
        }

        return new RollbackProblem($"the device now runs driver {currentVersion ?? "(none)"}, not {entry.New.Version ?? "a newer driver"} from this update. It was changed outside DYDUŚ.", true);
    }

    /// <summary>
    /// The entry that installed the driver <paramref name="device"/> runs now, or null when that driver did not come
    /// from DYDUŚ.
    /// </summary>
    public static HistoryEntry? InstalledNow(InstallHistory history, Device device)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(device);
        var last = history.Entries.LastOrDefault(e => e.IsDriver
            && string.Equals(e.DeviceInstanceId, device.InstanceId, StringComparison.OrdinalIgnoreCase)
            && e.Result is InstallResult.Installed or InstallResult.RebootRequired or InstallResult.RolledBack);
        return last is { Result: not InstallResult.RolledBack } && DeviceStateProblem(last, present: true, device.Driver?.Version) is null ? last : null;
    }

    /// <summary>
    /// The settings rules that keep the update of <paramref name="entry"/> from being offered again after its rollback:
    /// the version that was installed, then the one the source listed when that is another one (the PC maker's catalog
    /// offers it under that version, Microsoft's catalog under the first). WHY needed: the rolled-back driver is still
    /// the newest one, so the next check would offer it and tick it again. None for a graphics card and the devices of
    /// its package: their tab never ticks anything, and these rules are not about the vendor's releases.
    /// </summary>
    /// <param name="present">The devices of a scan.</param>
    public static IReadOnlyList<IgnoredUpdate> RulesAgainst(HistoryEntry entry, IReadOnlyCollection<Device> present)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(present);
        bool IsEntrys(Device d) => string.Equals(d.InstanceId, entry.DeviceInstanceId, StringComparison.OrdinalIgnoreCase);
        return GpuDevices.Find(present).Any(g => IsEntrys(g.Device)) || GpuPackageComponents.Find(present).Any(IsEntrys)
            ? []
            : [.. new[] { entry.New.Version, entry.OfferedVersion }
                .OfType<string>()
                .Distinct()
                .Select(version => new IgnoredUpdate(entry.DeviceInstanceId, entry.DeviceName, version))];
    }

    private static bool ReplacedOlderDriver(HistoryEntry entry) =>
        entry is { Result: InstallResult.Installed or InstallResult.RebootRequired, Old.InfName: not null, IsDriver: true }
        && DriverVersion.ParseOrNull(entry.Old.Version) is not null;

    public static RollbackPlan? Prepare(InstallHistory history, string id, out RollbackProblem? problem)
    {
        ArgumentNullException.ThrowIfNull(history);
        problem = null;
        var entry = history.Entries.FirstOrDefault(e => e.Id == id);
        if (entry is not { Result: InstallResult.Installed or InstallResult.RebootRequired })
        {
            problem = new RollbackProblem(entry is null ? $"no history entry '{id}'." : $"entry '{id}' did not install anything ({entry.Result}).", true);
            return null;
        }

        if (entry.Option is not null)
        {
            problem = new RollbackProblem("this entry is an option, not a driver.", true);
            return null;
        }

        if (entry.Addon is not null)
        {
            problem = new RollbackProblem("only an add-on of the driver was installed, the driver itself did not change. The restore point can undo it.", true);
            return null;
        }

        if (DriverVersion.ParseOrNull(entry.Old.Version) is not { } oldVersion || entry.Old.InfName is null)
        {
            problem = new RollbackProblem("the device had no driver before this update, so there is nothing to go back to.", true);
            return null;
        }

        if (NewerChange(history, entry) is { } newer)
        {
            problem = new RollbackProblem($"entry '{newer.Id}' changed this device's driver later. Only the newest change can be rolled back.", true);
            return null;
        }

        var device = DeviceScanner.Scan().FirstOrDefault(d => string.Equals(d.InstanceId, entry.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
        if (DeviceStateProblem(entry, device is not null, device?.Driver?.Version) is { } state)
        {
            problem = state;
            return null;
        }

        var platform = TargetPlatform.FromSystemInfo(SystemInfoReader.Read())!;
        string? inf;
        try
        {
            inf = entry.BackupFolder is { } folder ? FindBackupInf(folder, oldVersion) : DriverBackup.DriverStoreInf(entry.Old.InfName);
        }
        catch (Exception ex) when (ex is IOException or InfFormatException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            problem = new RollbackProblem($"the old driver can't be found: {ex.Message}", false);
            return null;
        }

        if (inf is null)
        {
            problem = new RollbackProblem($"the backup of entry '{id}' has no INF with version {oldVersion}.", false);
            return null;
        }

        bool inbox = entry.BackupFolder is null;

        // The backup is in an admin-only folder, but it is checked like any package: its catalog must be validly
        // signed and cover the INF (the signer is whoever signed the old driver, often the vendor).
        string? unsigned;
        bool revocationChecked = true;
        try
        {
            unsigned = Unsigned(inf, platform, inbox, out revocationChecked);
            if (inbox)
            {
                oldVersion = DriverInf.Load(inf).DriverVersion ?? oldVersion;
            }
        }
        catch (Exception ex) when (ex is IOException or InfFormatException or UnauthorizedAccessException)
        {
            unsigned = ex.Message;
        }

        if (unsigned is not null)
        {
            problem = new RollbackProblem($"the old driver failed its signature check: {unsigned}", false);
            return null;
        }

        return new RollbackPlan(entry, inf, oldVersion, revocationChecked);
    }

    public static RollbackOutcome Run(RollbackPlan plan, HistoryFile history)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(history);
        var entry = plan.Entry;
        var before = DeviceScanner.Scan();
        var windowsLog = WindowsInstallLogFile.Watch();
        var attempt = DriverInstaller.InstallOnDevice(entry.DeviceInstanceId, plan.InfPath, plan.OldVersion);
        var now = DeviceScanner.Scan();
        var after = now.FirstOrDefault(d => string.Equals(d.InstanceId, entry.DeviceInstanceId, StringComparison.OrdinalIgnoreCase));
        var (result, message) = Result(attempt, plan.OldVersion, after);
        var rollback = Entry(entry, history.Current.NewId(DateTimeOffset.Now), DateTimeOffset.Now, result, message, plan.OldVersion);
        history.Add(rollback);
        var others = new List<HistoryEntry>();
        foreach (var undone in AlsoPutBack(history.Current, entry, before, now, plan.OldVersion))
        {
            var other = Entry(undone, history.Current.NewId(DateTimeOffset.Now), DateTimeOffset.Now, InstallResult.RolledBack, attempt.RebootRequired ? Updater.RestartReason : null, plan.OldVersion);
            history.Add(other);
            others.Add(other);
        }

        OldBackups.Delete(history.Current);
        return new RollbackOutcome(rollback, attempt.RebootRequired)
        {
            Warning = result == InstallResult.RolledBack ? attempt.Error : null,
            WindowsLog = result != InstallResult.RolledBack && windowsLog() is { Length: > 0 } said ? said : null,
            Others = others,
        };
    }

    /// <summary>
    /// The entries that the rollback of <paramref name="entry"/> undid too: devices that got <paramref name="version"/> with it.
    /// WHY it happens: devices with the same driver share its service, and Windows can't run two versions of one service, so it
    /// takes them along (seen with two NVIDIA cards). Without an entry of their own the history would still name the other driver.
    /// </summary>
    /// <param name="before">The devices before the rollback.</param>
    /// <param name="now">The devices after it.</param>
    internal static IReadOnlyList<HistoryEntry> AlsoPutBack(InstallHistory history, HistoryEntry entry, IReadOnlyList<Device> before, IReadOnlyList<Device> now, DriverVersion version)
    {
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        return [.. now
            .Where(d => !Same(d.InstanceId, entry.DeviceInstanceId)
                && DriverVersion.ParseOrNull(d.Driver?.Version) == version
                && before.FirstOrDefault(b => Same(b.InstanceId, d.InstanceId)) is { } was
                && DriverVersion.ParseOrNull(was.Driver?.Version) != version)
            .Select(d => history.Entries.LastOrDefault(e => Same(e.DeviceInstanceId, d.InstanceId) && CanRollBack(history, e)))
            .OfType<HistoryEntry>()];
    }

    /// <summary>
    /// The other NVIDIA or AMD cards that a rollback of <paramref name="entry"/> takes along, for the question before it: those that
    /// run the same driver package.
    /// </summary>
    public static IReadOnlyList<Device> TakesAlong(HistoryEntry entry, IReadOnlyList<Device> present)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(present);
        var cards = GpuDevices.Find(present).Where(g => g.Vendor is GpuVendor.Nvidia or GpuVendor.Amd).Select(g => g.Device).ToList();
        return cards.Find(d => string.Equals(d.InstanceId, entry.DeviceInstanceId, StringComparison.OrdinalIgnoreCase)) is { Driver.InfPath: { } inf } card
            ? [.. cards.Where(d => d != card && string.Equals(d.Driver?.InfPath, inf, StringComparison.OrdinalIgnoreCase))]
            : [];
    }

    /// <summary>The history result of putting <paramref name="oldVersion"/> back, from Windows' answer and the device afterwards.</summary>
    internal static (InstallResult Result, string? Message) Result(InstallAttempt attempt, DriverVersion oldVersion, Device? after)
    {
        // WHY the error is added to every message: it can also name what else needs attention (a device that is enabled now,
        // an add-on that is missing).
        string With(string message) => attempt.Error is null ? message : $"{message}; {attempt.Error}";
        bool active = DriverVersion.ParseOrNull(after?.Driver?.Version) == oldVersion;
        return attempt.Outcome switch
        {
            InstallOutcome.Installed when active && !attempt.RebootRequired => (InstallResult.RolledBack, attempt.Error),
            InstallOutcome.Installed when attempt.RebootRequired => (InstallResult.RolledBack, With(Updater.RestartReason)),
            InstallOutcome.Installed => (InstallResult.Failed, With($"Windows reported success, but the device runs {after?.Driver?.Version ?? "no driver"}")),
            InstallOutcome.NoDevice => (InstallResult.Failed, With("the device is not present")),
            InstallOutcome.NotBetter => (InstallResult.Failed, With("Windows ranked the old driver as not better and kept the current one")),
            _ => (InstallResult.Failed, attempt.Error ?? "Windows could not install the old driver"),
        };
    }

    /// <summary>
    /// The history entry of a rollback of <paramref name="entry"/>: the drivers swap places, and it has no backup and no
    /// restore point of its own (the entry it undoes keeps them).
    /// </summary>
    /// <param name="installed">The version that went in, see <see cref="RollbackPlan.OldVersion"/>.</param>
    internal static HistoryEntry Entry(HistoryEntry entry, string id, DateTimeOffset time, InstallResult result, string? message, DriverVersion installed) => entry with
    {
        Id = id,
        Time = time,
        Old = entry.New,
        New = DriverVersion.ParseOrNull(entry.Old.Version) == installed ? entry.Old : entry.Old with { Version = installed.ToString(), Date = null },
        BackupFolder = null,
        Source = SourcePrefix + entry.Id,
        Result = result,
        Message = message,
        RestorePoint = null,

        // WHY not the entry's: that is who signed the driver that goes out.
        Signer = null,
    };

    /// <summary>The INF in the backup folder whose DriverVer is the old version (exactly one).</summary>
    private static string? FindBackupInf(string folder, DriverVersion version)
    {
        if (DriverBackup.OpenEntry(folder) is not { } dir)
        {
            return null;
        }

        var matches = Directory.EnumerateFiles(dir.FullName, "*.inf")
            .Where(f => DriverInf.Load(f).DriverVersion == version)
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>
    /// Null when the INF's catalog is validly signed and covers it, otherwise why not. WHY a revocation check that
    /// can't run is accepted here (and only here): a rollback is most needed when the update broke the network, and
    /// then the revocation servers can't be reached. The backup is local and admin-only; a certificate known to be
    /// revoked still fails.
    /// </summary>
    /// <param name="inbox">The INF is Windows' own copy of an old driver that was not backed up, because it ships with Windows.</param>
    internal static string? Unsigned(string infPath, TargetPlatform platform, bool inbox, out bool revocationChecked)
    {
        revocationChecked = true;
        SignatureCheck check;
        if (inbox)
        {
            check = SignatureVerifier.VerifySystemFile(infPath, acceptRevocationOffline: true);
        }
        else
        {
            var inf = PackageInf.Read(Path.GetFileName(infPath), DriverInf.Load(infPath), platform);
            if (inf.CatalogFile is null)
            {
                return "the INF names no catalog file";
            }

            string catalog = Path.Combine(Path.GetDirectoryName(infPath)!, inf.CatalogFile);
            check = SignatureVerifier.VerifyCatalogMember(catalog, infPath, acceptRevocationOffline: true);
        }

        revocationChecked = check.RevocationChecked;
        return check.IsTrusted ? null : check.Describe();
    }
}
