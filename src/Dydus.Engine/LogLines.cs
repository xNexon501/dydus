using System.Globalization;
using Dydus.Core.Backup;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.History;
using Dydus.Core.Logging;

namespace Dydus.Engine;

/// <summary>
/// English lines that tell what a run did, shared by the CLI's output and the app's logs. They are technical
/// diagnostics (a user pastes them into a bug report), so they are not translated.
/// </summary>
public static class LogLines
{
    /// <summary>The line for a progress event, or null for one that is not worth a line (download progress).</summary>
    public static string? Event(UpdateEvent e) => e switch
    {
        DownloadStarted d => $"[{d.Index + 1}/{d.Count}] Downloading {d.Device.DisplayName}...",
        DownloadFinished { Shared: true } d => $"[{d.Index + 1}] Same file as another driver of this run, downloaded once: {d.Download.FileName} ({Size(d.Bytes)})",
        DownloadFinished d => $"[{d.Index + 1}] Downloaded {d.Download.Url.AbsoluteUri} ({Size(d.Bytes)}), {Hashes(d.Download)}",
        DownloadJoined j => $"[{j.Index + 1}] Another driver of this run is downloading the same file, waiting for it",
        VerifyStarted v => $"[{v.Index + 1}] Checking the signature...",
        PackageVerified v => $"[{v.Index + 1}] Verified: {v.File} is signed by {v.Signer} and fits the device",
        NotGoingIn n => $"[{n.Index + 1}] Does not go in: {n.Reason}",
        WaitingForDownloads w => $"[{w.Index + 1}] Waiting for the other downloads before the network driver (its install drops the connection)...",
        CatalogBusyWait q => $"[{q.Index + 1}] Microsoft Update Catalog is busy, waiting {Seconds(q.Wait)} s",
        RestorePointStarted => "Creating a restore point...",
        RestorePointTurningOn => "Turning System Restore on for the system drive...",
        RestorePointOff o => o.ByPolicy ? "System Restore is turned off by a policy" : "System Restore is turned off",
        RestorePointAsked => "Asking what to do without System Restore...",
        RestorePointSkipped => "Going on without a restore point (chosen by the user)",
        RestorePointReused r => $"Windows creates at most one restore point per 24 hours, so it kept the existing one{When(r.Point)} (#{r.Point.SequenceNumber}). It also covers this run.",
        RestorePointReady r => $"Restore point #{r.Point.SequenceNumber} created",
        RestorePointNotClosed => "Warning: could not close the restore point.",
        InstallStarted { Addons: { } addons } s => $"[{s.Index + 1}/{s.Count}] Installing the add-on {addons} on {s.Device.DisplayName}...",
        InstallStarted s => $"[{s.Index + 1}/{s.Count}] Installing {s.Device.DisplayName} {s.Version}...",
        LookingForMore => "Looking for devices that appeared or changed...",
        LookingFailed f => $"The look for new devices failed: {f.Error}",
        WaitingForDevices w => $"{string.Concat(w.Indices.Select(i => $"[{i + 1}] "))}The device is not there, giving Windows a few more seconds...",
        MoreFound { Items.Count: 0 } => "Nothing more to install",
        RunEnding => "Cleaning up...",
        MoreFound m => $"Found {m.Items.Count} more: {string.Join("; ", m.Items.Select(Planned))}",
        EntryRecorded r => $"[{r.Index + 1}] {Entry(r.Entry)}",
        WindowsLogged w => $"[{w.Index + 1}] {WindowsSaid(w.Text)}",
        WorkFolderNotDeleted w => $"Warning: could not delete {w.Path}: {w.Error}",
        GpuPackageExtracting => "Unpacking and checking the drivers...",
        GpuPartSkipped p => $"{p.Device.DisplayName} is left as it is: {p.Reason}",
        NvidiaPcfDecided { Decision.Pass: true } d => $"NVIDIA platform controller (NVPCF) is installed too: {d.Decision.Reason}",
        NvidiaPcfDecided d => $"NVIDIA platform controller (NVPCF) is not installed: {d.Decision.Reason}",
        GpuOptionNote n => $"{GpuOptions.Name(n.Option)}: {n.Reason}",
        GpuOptionsStarted => "Changing the options...",
        VisualCppInstalled v => $"Microsoft's Visual C++ runtime {v.Version} is installed too, AMD Software needs it",
        GpuAppInstallStarted => "Installing AMD Software, this takes a minute or more...",
        GpuInstallStarted s => $"Installing {s.Version} on {s.Device.DisplayName}...",
        PackageRemovalStarted s => $"Removing {s.Candidate.Package.PublishedName} ({s.Candidate.Package.OriginalName})...",
        CopyStarted c => $"[{c.Index + 1}/{c.Count}] Copying the package for {c.Device.DisplayName} from the folder...",
        CopyFinished c => $"[{c.Index + 1}] Copied ({Size(c.Bytes)}); every file matches the folder's SHA-256 list",
        SaveStarted s => $"[{s.Index + 1}] Writing to the folder and reading it back...",
        PackageSaved s => $"[{s.Index + 1}] Saved to {s.Folder} ({Size(s.Bytes)})",
        PackageNotSaved n => $"[{n.Index + 1}] {n.Entry.Device.DisplayName}: {NotSaved(n.Entry)}",
        AddonStaged { Error: null } a => $"[{a.Index + 1}] Added {a.Inf} (an add-on of the driver) to the driver store",
        AddonStaged a => $"[{a.Index + 1}] Warning: the add-on {a.Inf} was not added to the driver store: {a.Error}",
        BackupChecking c => $"[{c.Index + 1}/{c.Count}] Checking the signature of {c.Item.Package.OriginalName} ({c.Item.Devices[0].DisplayName})...",
        BackupCopying c => $"[{c.Index + 1}/{c.Count}] Saving {c.Item.Package.OriginalName} ({c.Item.Devices[0].DisplayName})...",
        BackupEntryDone d => $"[{d.Index + 1}] {Saved(d.Entry)}",
        BackupReadingBack { Index: 0 } r => $"Reading {r.Count} drivers back from the drive...",
        _ => null,
    };

    /// <summary>The part of Windows' own install log about a driver that did not go in.</summary>
    public static string WindowsSaid(string text) => $"Windows' own log of it (setupapi.dev.log), shortened:\n{text}";

    /// <summary>Why a package a device uses is not in the backup.</summary>
    public static string LeftOut(BackupOmission omission)
    {
        ArgumentNullException.ThrowIfNull(omission);
        string reason = omission.Reason switch
        {
            BackupLeftOut.Graphics => "part of a graphics card's driver",
            BackupLeftOut.Printer => "a printer driver",
            BackupLeftOut.Firmware => "firmware, not a driver",
            BackupLeftOut.WindowsDriverAddon => "an add-on of a driver that comes with Windows",
            _ => "used only by a device that a program makes",
        };
        return $"Left out of the backup: {omission.Package.OriginalName} ({omission.Package.PublishedName}), {reason}";
    }

    /// <summary>What happened to one driver of a backup, with the add-ons that were left out.</summary>
    public static string Saved(BackupSaveEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string line = entry.Saved is { } saved
            ? $"Saved {entry.Item.Package.OriginalName} to {saved.Folder} ({Size(entry.Bytes)}, {saved.Addons.Count} add-ons)"
            : $"{entry.Item.Package.OriginalName} is not saved: {entry.Message}";
        return string.Concat(entry.AddonProblems.Select(p => $"; its add-on {p.Package.OriginalName} is not saved: {p.Reason}").Prepend(line));
    }

    /// <summary>Why a planned package is not in the offline folder (or that it already was).</summary>
    public static string NotSaved(OfflineSaveEntry entry) => entry.Result switch
    {
        OfflineSaveResult.AlreadyInFolder => $"already in the folder ({entry.Folder})",
        OfflineSaveResult.NotAnUpdate => $"not saved, {entry.Message}",
        OfflineSaveResult.Cancelled => "cancelled, not saved",
        _ => $"failed, {entry.Message}",
    };

    /// <summary>One planned graphics card: installed driver, the maker's release and the options that go in with it.</summary>
    public static string Planned(CardPlan card)
    {
        ArgumentNullException.ThrowIfNull(card);
        string options = card.Options.Count == 0 ? "none" : string.Join(", ", card.Options.Select(GpuOptions.Name));
        return $"{Planned(card.Check)}, advanced options: {options}";
    }

    /// <summary>One graphics card with a driver to install: installed driver and the maker's release.</summary>
    public static string Planned(GpuCheck card)
    {
        ArgumentNullException.ThrowIfNull(card);
        var (device, offer) = (card.Gpu.Device, card.Offer ?? throw new ArgumentException("The card has no offer.", nameof(card)));
        return $"{device.DisplayName}: {device.Driver?.Version ?? "no driver"} -> {offer.Name} ({offer.Vendor}, {card.Channel})";
    }

    /// <summary>One planned update: device, installed and new version, source.</summary>
    public static string Planned(DeviceUpdateCheck item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var offer = item.Best ?? throw new ArgumentException("The item has no offer.", nameof(item));
        return item.AddonNames is { } addons
            ? $"{item.Device.DisplayName}: add-on {addons} ({offer.Candidate.Source}), the driver {item.Device.Driver?.Version} stays"
            : $"{item.Device.DisplayName}: {item.Device.Driver?.Version ?? "no driver"} -> {offer.Candidate.Version} ({offer.Candidate.Source})"
                + (item.ReplacesGeneric ? $", {MakersDriver}" : "");
    }

    /// <summary>Said next to an offer with a lower version number (<see cref="DeviceUpdateCheck.ReplacesGeneric"/>).</summary>
    public const string MakersDriver = "the maker's driver instead of Windows' general one";

    /// <summary>How an update run ended, for a log's header: its result and a one-line summary.</summary>
    public static (LogResult Result, string Summary) Outcome(UpdateOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var drivers = outcome.Entries.Where(e => e.Option is null).ToList();
        var options = outcome.Entries.Where(e => e.Option is not null).ToList();
        int installed = drivers.Count(e => e.Result is InstallResult.Installed or InstallResult.RebootRequired);
        int kept = drivers.Count(e => e.Result == InstallResult.KeptCurrent);
        int failed = drivers.Count - installed - kept;
        int failedOptions = options.Count(e => e.Result == InstallResult.Failed);
        string driverCounts = $"{installed} installed, {kept} kept the current driver, {failed} not installed";
        string optionCounts = $"options: {options.Count - failedOptions} changed, {failedOptions} failed";
        string counts = (options.Count == 0 ? driverCounts : drivers.Count == 0 ? optionCounts : $"{driverCounts}, {optionCounts}")
            + (outcome.RebootRequired ? ", restart needed" : "");
        return outcome.Stop switch
        {
            UpdateStop.NoRestorePoint => (LogResult.Failed, NoRestorePoint(outcome.RestorePointError)),
            UpdateStop.Cancelled => (LogResult.Cancelled, "cancelled: " + counts),
            _ => (outcome.AllSucceeded ? LogResult.Succeeded : installed + kept + options.Count - failedOptions > 0 ? LogResult.Partly : LogResult.Failed, counts),
        };
    }

    /// <summary>What the time of a run went to, for its log's last line.</summary>
    public static string Times(RunTimes times)
    {
        ArgumentNullException.ThrowIfNull(times);
        var parts = times.Parts.Select(p => $"{Name(p.Activity)} {RunLog.Seconds(p.Time)}{(p.Activity == RunActivity.Downloading ? Speed(p.Time) : "")}").ToList();
        return $"{(parts.Count == 0 ? "" : $"Partly at the same time: {string.Join(", ", parts)}. ")}Nothing going on: {RunLog.Seconds(times.Idle)}";

        string Speed(TimeSpan time) => string.Create(CultureInfo.InvariantCulture, $" ({Size(times.Bytes)}, {times.Bytes / Math.Max(time.TotalSeconds, 0.1) / (1024 * 1024):0.0} MB/s)");

        static string Name(RunActivity activity) => activity switch
        {
            RunActivity.Lookup => "asking the catalog",
            RunActivity.Downloading => "downloading",
            RunActivity.Copying => "copying",
            RunActivity.Checking => "unpacking and checking",
            RunActivity.Installing => "installing",
            RunActivity.RestorePoint => "making the restore point",
            RunActivity.Question => "System Restore question",
            RunActivity.Catalog => "waiting for the busy catalog",
            RunActivity.Devices => "waiting for devices",
            RunActivity.Looking => "looking for more",
            _ => "cleaning up",
        };
    }

    /// <summary>The run stopped before installing anything: no restore point could be created.</summary>
    public static string NoRestorePoint(string? error) =>
        $"no restore point could be created ({error ?? "unknown error"}), so nothing was installed or removed";

    /// <summary>What happened to one device of an update run, e.g. <c>installed</c>.</summary>
    public static string Result(InstallResult result) => result switch
    {
        InstallResult.Installed => "installed",
        InstallResult.RebootRequired => "installed, restart needed",
        InstallResult.KeptCurrent => "not installed, the current driver stays",
        InstallResult.RolledBack => "rolled back",
        _ => "FAILED",
    };

    /// <summary>What happened to the device of a history entry.</summary>
    public static string Result(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Option is not null ? entry.Result switch
        {
            InstallResult.Installed => "done",
            InstallResult.RebootRequired => "done, restart needed",
            InstallResult.RolledBack => "undone",
            _ => Result(entry.Result),
        }
        : entry is { Addon: not null, Result: InstallResult.KeptCurrent } ? "not installed, the add-on is already there" : Result(entry.Result);
    }

    /// <summary>What a history entry changed: the driver's versions, or the add-ons installed on top of it.</summary>
    public static string Versions(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.Option is { } option
            ? GpuOptionRun.OptionOf(entry) is { } known ? GpuOptions.Name(known) : $"option {option.Option}"
            : entry.Addon is { } addon
            ? $"add-on {addon}"
            : $"{entry.Old.Version ?? "no driver"} -> {entry.New.Version ?? "(after restart)"}";
    }

    /// <summary>One history entry on one line: device, versions, result and, for a failure, why.</summary>
    public static string Entry(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        // WHY a colon for an option: its name is a verb ("Disable Ansel"), and "Disable Ansel  done" reads like a list.
        string line = $"{entry.DeviceName}: {Versions(entry)}{(entry.Option is null ? "  " : ": ")}{Result(entry)}";
        return Message(entry) is { } message ? $"{line} ({message})" : line;
    }

    /// <summary>
    /// The entry's message when it says more than its result. WHY not simply none for "restart needed": such an entry
    /// can also carry a warning (the vendor's installer failed after the driver went in, an add-on is missing), and
    /// only the part that repeats the result may be left out.
    /// </summary>
    public static string? Message(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Result != InstallResult.RebootRequired || entry.Message is not { } message || !message.StartsWith(Updater.RestartReason, StringComparison.Ordinal))
        {
            return entry.Message;
        }

        string more = message[Updater.RestartReason.Length..].TrimStart(';', ' ');
        return more.Length > 0 ? more : null;
    }

    /// <summary>What happened to one driver package of a cleanup.</summary>
    public static string Removal(PackageRemoval removal)
    {
        ArgumentNullException.ThrowIfNull(removal);
        var package = removal.Candidate.Package;
        return $"{package.PublishedName} ({package.OriginalName}): " + removal.Result switch
        {
            PackageRemovalResult.Removed => "removed",
            PackageRemovalResult.InUse => $"kept, a device still uses it ({removal.Message})",
            PackageRemovalResult.Changed => $"not removed: {removal.Message}",
            _ => $"FAILED: {removal.Message}",
        };
    }

    /// <summary>How a cleanup ended, for a log's header: its result and a one-line summary.</summary>
    public static (LogResult Result, string Summary) Outcome(CleanupOutcome outcome, int chosen)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var removed = outcome.Removals.Where(r => r.Result == PackageRemovalResult.Removed).Select(r => r.Candidate).ToList();
        string counts = $"removed {removed.Count} of {chosen} packages, {StoreCleanup.FormatSize(StoreCleanup.TotalSize(removed), CultureInfo.InvariantCulture)} freed"
            + (outcome.RestartWindows ? ", restart needed" : "");
        return outcome.Stop switch
        {
            UpdateStop.NoRestorePoint => (LogResult.Failed, NoRestorePoint(outcome.RestorePointError)),
            UpdateStop.Cancelled => (LogResult.Cancelled, "cancelled: " + counts),
            _ => (removed.Count == chosen ? LogResult.Succeeded : LogResult.Failed, counts),
        };
    }

    /// <summary>What a device fix did.</summary>
    public static string Fix(DeviceFixOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.Result switch
        {
            DeviceFixResult.Works => "Done: the device works now.",
            DeviceFixResult.StillProblem => $"Done, but the device still reports a problem: {outcome.Message}",
            DeviceFixResult.RestartWindows => "Done. Restart Windows to finish.",
            DeviceFixResult.NotBack => "The device was uninstalled and Windows has not found it again yet. Restart Windows.",
            DeviceFixResult.NotAllowed => $"Nothing changed: {outcome.Message}",
            _ => $"FAILED: {outcome.Message}",
        };
    }

    /// <summary>The fix's note when Windows picked another driver for the device, or null.</summary>
    public static string? FixDriverChange(DeviceFixOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        return outcome.DriverBefore is { } before && outcome.Device?.Driver is { } now
            ? $"Windows chose a different driver: {DeviceFixer.Describe(now)} (before: {DeviceFixer.Describe(before)})."
            : null;
    }

    /// <summary>A graphics card's check result: the card, its driver, and the vendor's offer (one line each).</summary>
    public static IReadOnlyList<string> Gpu(GpuCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        var device = check.Gpu.Device;
        var lines = new List<string>
        {
            device.DisplayName,
            $"driver {device.Driver?.Version ?? "none"}{(device.Driver?.Date is { } date ? $" ({Date(date)})" : "")}, {device.Driver?.Provider ?? "no provider"}",
        };
        if (check.Error is not null)
        {
            lines.Add(check.Error);
        }
        else if (check.LeftOut is { } left)
        {
            lines.Add($"Intel's own newest driver ({left.New.Version ?? left.Source}) could not be used on {Date(DateOnly.FromDateTime(left.Time.LocalDateTime))}: {left.Message}. It is tried again after a week or with a newer DYDUŚ.");
        }
        else if (check.Offer is not { } offer)
        {
            lines.Add(check.Gpu.Vendor == GpuVendor.Intel
                ? "Neither Intel's own list nor the Microsoft Update Catalog has a driver for this card."
                : $"{check.Gpu.Vendor} offers no {check.Channel} driver for this card.");
        }
        else
        {
            string state = check.State switch
            {
                GpuUpdateState.UpdateAvailable => "UPDATE AVAILABLE",
                GpuUpdateState.UpToDate => "up to date",
                GpuUpdateState.NotInstalled => $"INSTALL AVAILABLE: the card has no {check.Gpu.Vendor} driver now (none, or Windows' basic display driver)",
                GpuUpdateState.NoVendorDriver => $"not offered: the card runs a driver from {device.Driver?.Provider ?? "another provider"}, not from {check.Gpu.Vendor} (often a laptop maker's driver)",
                GpuUpdateState.NotAnUpdateForThisCard => GpuNotAnUpdate(check),
                GpuUpdateState.CardSpecificDriver => "not offered: the current driver is made for this exact card (often by the laptop maker), and this one is generic",
                GpuUpdateState.OtherCardInTheWay when check.Gpu.Vendor == GpuVendor.Amd => $"not offered: Windows would also put it on the other {check.InTheWay}, and it is not an update for that card",
                GpuUpdateState.OtherCardInTheWay => $"not offered: NVIDIA's setup would also replace the driver of {check.InTheWay}, which is newer or comes from the PC's maker",
                _ => "not offered: the installed version can't be compared",
            };
            lines.Add($"{(check.Channel == GpuChannel.Whql ? "WHQL" : check.Channel)}: {offer.Name} ({Date(offer.Date)}), {state}");
        }

        if (GpuChecker.PointsToIntel(check))
        {
            lines.Add("Intel's page that looks for one:");
            lines.Add(GpuChecker.IntelDriverPage.ToString());
        }

        return lines;
    }

    /// <summary>Why a card's offer is not offered again: an earlier attempt showed it is no update for this card.</summary>
    public static string GpuNotAnUpdate(GpuCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        string when = check.EarlierAttempt is { } attempt ? Date(DateOnly.FromDateTime(attempt.Time.ToLocalTime().DateTime)) : "?";
        return $"not offered: an attempt on {when} showed {check.Offer?.Version} is not an update for this card's current driver (often a laptop maker's driver; check the maker's support page)";
    }

    /// <summary>WHY invariant: these lines are English diagnostics; a Thai Buddhist calendar would log 2569 for 2026.</summary>
    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Which published hashes the download matched (the downloader refuses a file whose hash differs).</summary>
    internal static string Hashes(PackageDownload download)
    {
        var names = new List<string>();
        if (download.Sha256 is not null)
        {
            names.Add("SHA-256");
        }

        if (download.Sha512 is not null)
        {
            names.Add("SHA-512");
        }

        if (download.Sha1 is not null)
        {
            names.Add("SHA-1");
        }

        if (download.Md5 is not null)
        {
            names.Add("MD5");
        }

        return names.Count switch
        {
            0 => "no hash published by the source, so the signature is what decides",
            1 => $"{names[0]} matches",
            _ => $"{string.Join(" and ", names)} match",
        };
    }

    /// <summary>WHY bytes below 1 KB: an empty or tiny download is itself a clue, and rounding it up would hide it.</summary>
    private static string Size(long bytes) => bytes switch
    {
        >= 1024 * 1024 => string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.0} MB"),
        >= 1024 => string.Create(CultureInfo.InvariantCulture, $"{(bytes + 1023) / 1024} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes} bytes"),
    };

    private static string Seconds(TimeSpan wait) => Math.Ceiling(wait.TotalSeconds).ToString("0", CultureInfo.InvariantCulture);

    private static string When(Windows.RestorePointHandle point) =>
        point.CreationTime is { } time ? string.Create(CultureInfo.InvariantCulture, $" from {time.ToLocalTime():yyyy-MM-dd HH:mm}") : "";
}
