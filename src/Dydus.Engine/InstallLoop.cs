using System.ComponentModel;
using Dydus.Core;
using Dydus.Core.Backup;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>
/// The install half of a run. Everything that can go on next to an install does: the downloads, and unpacking and checking
/// the packages. Windows installs one package at a time, and the next one is whichever is ready first in plan order;
/// network drivers wait until nothing needs the connection any more. At the end it looks for devices that appeared or
/// changed through the installs (<see cref="MoreWork"/>) and goes on with what they need. Every planned item ends in one
/// history entry.
/// </summary>
internal sealed class InstallLoop : IAsyncDisposable
{
    /// <summary>How often a run looks for more at its end. WHY a limit: a device that keeps changing must not keep the run going.</summary>
    internal const int MaxLooks = 3;

    /// <summary>How often a package is checked again because its device changed meanwhile.</summary>
    private const int MaxChecks = 3;

    /// <summary>A planned driver.</summary>
    private sealed class Slot(int index, DeviceUpdateCheck item, Task<Updater.Fetched> download, bool graphics)
    {
        public int Index => index;

        public DeviceUpdateCheck Item { get; set; } = item;

        /// <summary>The instance ID the plan names. The device can have another one by now.</summary>
        public string PlannedId { get; } = item.Device.InstanceId;

        public Task<Updater.Fetched> Download => download;

        /// <summary>An Intel graphics card: its driver is a package like the others, and only it may get one that way.</summary>
        public bool Graphics => graphics;

        public Task<Checked> Ready { get; set; } = null!;

        public bool Done { get; set; }

        /// <summary>The device was not there; it is looked for again once everything else is in.</summary>
        public bool Missing { get; set; }

        public bool WaitedFor { get; set; }

        public bool IsNetwork => InstallPlan.WaitsForAllDownloads(Item.Device.ClassName);
    }

    /// <summary>A graphics card with its maker's package.</summary>
    private sealed class CardSlot(int index, ICardInstall card)
    {
        public int Index => index;

        public ICardInstall Card => card;

        public bool Done { get; set; }
    }

    /// <summary>What checking a package for <paramref name="Device"/> said: a package, why it is no update, or why it can't be used.</summary>
    private sealed record Checked(Updater.Fetched? Fetched, Device Device, VerifiedPackage? Package, string? NotAnUpdate, string? Error, bool Unusable = false);

    private readonly Updater.InstallCalls _calls;
    private readonly Task<RestorePointStep> _restore;
    private readonly TaskCompletionSource _firstVerified;
    private readonly HistoryFile _history;
    private readonly IProgress<UpdateEvent>? _progress;
    private readonly MoreWork? _more;
    private readonly CancellationToken _background;
    private readonly CancellationToken _ct;
    private readonly SemaphoreSlim _checks;
    private readonly List<Slot> _slots = [];
    private readonly List<CardSlot> _cards = [];
    private readonly SortedDictionary<int, HistoryEntry> _entries = [];
    private readonly HashSet<string> _known = new(StringComparer.OrdinalIgnoreCase);

    private RestorePointHandle? _point;
    private bool _restoreReady;

    /// <summary>The first row number no item has yet.</summary>
    private int _next;

    /// <summary>An add-on of the driver being installed asked for a restart; its entry takes it over.</summary>
    private bool _addonRestart;

    /// <summary>
    /// Reads what Windows logged since the install that runs now began. Null between installs. WHY: a failed download must not
    /// come with what Windows wrote about the driver before it.
    /// </summary>
    private Func<string>? _windowsLog;

    /// <summary>Nothing else needs the connection any more.</summary>
    private bool _networkTurn;
    private bool _networkAnnounced;
    private bool _lookDue;
    private int _looks;

    /// <param name="background">Stops the checks; also cancelled when the run ends early.</param>
    /// <param name="ct">The user's Stop: what has not started is recorded as cancelled.</param>
    public InstallLoop(
        Updater.InstallCalls calls,
        Task<RestorePointStep> restore,
        TaskCompletionSource firstVerified,
        HistoryFile history,
        IProgress<UpdateEvent>? progress,
        MoreWork? more,
        CancellationToken background,
        CancellationToken ct)
    {
        _calls = calls;
        _restore = restore;
        _firstVerified = firstVerified;
        _history = history;
        _progress = progress;
        _more = more;
        _lookDue = more?.HasUnchecked == true;
        _background = background;
        _ct = ct;
        _checks = new SemaphoreSlim(calls.ParallelChecks);
    }

    /// <summary>
    /// Adds planned drivers; their packages are unpacked and checked as soon as they are there. WHY so early: that takes
    /// seconds for a big package, and Windows can install another one meanwhile.
    /// </summary>
    /// <param name="graphics">They are Intel graphics cards.</param>
    public void Add(IReadOnlyList<DeviceUpdateCheck> items, DownloadRun<Updater.Fetched> downloads, bool graphics = false)
    {
        for (int i = 0; i < items.Count; i++)
        {
            var slot = new Slot(_next++, items[i], downloads.Items[i], graphics);
            slot.Ready = CheckWhenThereAsync(slot);
            _slots.Add(slot);
        }
    }

    public void Add(ICardInstall card) => _cards.Add(new CardSlot(_next++, card));

    /// <summary>The number of the next row.</summary>
    public int Next => _next;

    public async Task<UpdateOutcome> RunAsync()
    {
        try
        {
            foreach (var device in TryScan() ?? [])
            {
                _known.Add(device.InstanceId);
            }

            return await LoopAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            return StopHere(UpdateStop.Cancelled, Updater.CancelledReason);
        }
    }

    /// <summary>Waits for the checks that still run. WHY: they read the work folder, which the caller deletes.</summary>
    public async ValueTask DisposeAsync()
    {
        await AllDoneAsync(_slots.Select(s => s.Ready)).ConfigureAwait(false);
        _checks.Dispose();
    }

    /// <summary>Waits for all, whatever their outcome.</summary>
    private static async Task AllDoneAsync(IEnumerable<Task> tasks) =>
        await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private async Task<UpdateOutcome> LoopAsync()
    {
        while (true)
        {
            // WHY only here and before each install: a PnP install can't be stopped halfway.
            _ct.ThrowIfCancellationRequested();

            // WHY watched all the time: if the restore point fails, the run stops now, not after a download.
            if (_restore.IsCompleted && await RestoreStopAsync().ConfigureAwait(false) is { } stop)
            {
                return stop;
            }

            if (_slots.FirstOrDefault(s => !s.Done && !s.Missing && s.Ready.IsCompleted && (_networkTurn || !s.IsNetwork)) is { } slot)
            {
                if (await InstallAsync(slot).ConfigureAwait(false) is { } stopped)
                {
                    return stopped;
                }
            }
            else if (_cards.FirstOrDefault(c => !c.Done && c.Card.Ready.IsCompleted) is { } card)
            {
                if (await InstallAsync(card).ConfigureAwait(false) is { } stopped)
                {
                    return stopped;
                }
            }
            else if (!await WaitForNextAsync().ConfigureAwait(false)
                && !await FindMissingAsync().ConfigureAwait(false)
                && !await LookAgainAsync().ConfigureAwait(false)
                && !await StartNetworkAsync().ConfigureAwait(false))
            {
                return Outcome(UpdateStop.Completed);
            }
        }
    }

    /// <summary>Waits until something else is ready. False when only network drivers and missing devices are left, or nothing.</summary>
    private async Task<bool> WaitForNextAsync()
    {
        var open = _slots.Where(s => !s.Done && !s.Missing && (_networkTurn || !s.IsNetwork)).Select(s => (Task)s.Ready)
            .Concat(_cards.Where(c => !c.Done).Select(c => c.Card.Ready))
            .ToList();
        if (open.Count == 0)
        {
            return false;
        }

        AnnounceNetwork();
        if (!_networkAnnounced)
        {
            open.AddRange(_slots.Where(s => !s.Done && s.IsNetwork).Select(s => s.Ready));
        }

        if (!_restoreReady)
        {
            open.Add(_restore);
        }

        await Task.WhenAny(open).WaitAsync(_ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Says once that a network driver which is ready waits for the others.</summary>
    private void AnnounceNetwork()
    {
        if (!_networkAnnounced && _slots.FirstOrDefault(s => !s.Done && s.IsNetwork && s.Ready.IsCompleted) is { } waiting)
        {
            _networkAnnounced = true;
            _progress?.Report(new WaitingForDownloads(waiting.Index));
        }
    }

    /// <summary>
    /// The network drivers' turn, once every download and check is done. WHY the checks too: they ask whether a
    /// certificate was revoked, and an install of a network driver drops the connection. False when there is none left.
    /// </summary>
    private async Task<bool> StartNetworkAsync()
    {
        if (_networkTurn || !_slots.Any(s => !s.Done))
        {
            return false;
        }

        var rest = AllDoneAsync(_slots.Where(s => !s.Done).Select(s => s.Ready));
        if (!rest.IsCompleted)
        {
            AnnounceNetwork();
            await rest.WaitAsync(_ct).ConfigureAwait(false);
        }

        _networkTurn = true;
        return true;
    }

    /// <summary>
    /// Gives devices that were not there another chance: waits until Windows has finished what it is doing and looks a few
    /// more seconds. False when none is missing. WHY only at the end: whatever is still going in may bring them back.
    /// </summary>
    private async Task<bool> FindMissingAsync()
    {
        var missing = _slots.Where(s => s is { Done: false, Missing: true }).ToList();
        if (missing.Count == 0)
        {
            return false;
        }

        _progress?.Report(new WaitingForDevices([.. missing.Select(s => s.Index)]));
        await Task.Run(_calls.WaitForInstalls, _ct).WaitAsync(_ct).ConfigureAwait(false);
        long until = Environment.TickCount64 + (long)_calls.MissingWait.TotalMilliseconds;
        while ((TryScan() is not { } now || missing.Any(s => DeviceMatch.Find(s.Item.Device, now, _known) is null)) && Environment.TickCount64 < until)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), _ct).ConfigureAwait(false);
        }

        foreach (var slot in missing)
        {
            (slot.Missing, slot.WaitedFor) = (false, true);
        }

        return true;
    }

    /// <summary>
    /// Looks for devices that appeared or changed through the installs, and for the ones the check did not get to. True
    /// when there is more to install. WHY a failure only ends the looking: everything the user chose is already in.
    /// </summary>
    private async Task<bool> LookAgainAsync()
    {
        if (_more is null || !_lookDue || _looks >= MaxLooks)
        {
            return false;
        }

        _lookDue = false;
        _looks++;
        _progress?.Report(new LookingForMore());
        IReadOnlyList<DeviceUpdateCheck> found;
        try
        {
            found = await _more.Find([.. _slots.Select(s => (s.PlannedId, s.Item))], [.. _entries.Values], _ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_ct.IsCancellationRequested)
        {
            _progress?.Report(new LookingFailed(ex.Message));
            return false;
        }

        _progress?.Report(new MoreFound(_next, found));
        if (found.Count == 0)
        {
            return false;
        }

        Add(found, _more.Download(found, _next));
        (_networkTurn, _networkAnnounced) = (false, false);
        return true;
    }

    private UpdateOutcome Outcome(UpdateStop stop, RestorePointStep? step = null) => new([.. _entries.Values], stop, step?.Result, step?.Error);

    /// <summary>Takes the restore point over; an outcome when the run may not install anything.</summary>
    private async Task<UpdateOutcome?> RestoreStopAsync()
    {
        if (_restoreReady)
        {
            return null;
        }

        var step = await _restore.WaitAsync(_ct).ConfigureAwait(false);
        if (step.Stop is { } stop)
        {
            return stop == UpdateStop.Cancelled
                ? StopHere(UpdateStop.Cancelled, Updater.CancelledReason)
                : StopHere(UpdateStop.NoRestorePoint, Updater.NoRestorePointReason, step);
        }

        (_point, _restoreReady) = (step.Handle, true);
        return null;
    }

    private UpdateOutcome StopHere(UpdateStop stop, string reason, RestorePointStep? step = null)
    {
        foreach (var slot in _slots.Where(s => !s.Done))
        {
            // WHY the download's own error first: a package that already failed (bad hash, not in the catalog) must say so,
            // not "cancelled".
            Fail(slot, slot.Download is { IsFaulted: true } failed ? failed.Exception!.InnerException!.Message : reason);
        }

        foreach (var card in _cards.Where(c => !c.Done))
        {
            card.Done = true;
            Record(card.Index, card.Card.NotInstalled(reason, _point));
            if (card.Card.OtherNotInstalled(_point) is { } other)
            {
                Record(_next++, other);
            }
        }

        return Outcome(stop, step);
    }

    private void Record(int index, HistoryEntry entry)
    {
        if (_addonRestart && entry.Result != InstallResult.RebootRequired)
        {
            entry = entry with { RestartNeeded = true };
        }

        _addonRestart = false;
        _lookDue |= entry.Result is InstallResult.Installed or InstallResult.RebootRequired;
        _history.Add(entry);
        _entries[index] = entry;
        _progress?.Report(new EntryRecorded(index, entry));
        if (entry.Result is InstallResult.Failed or InstallResult.KeptCurrent && _windowsLog?.Invoke() is { Length: > 0 } said)
        {
            // Once: a second device of the same install failed for what is in there too.
            _windowsLog = null;
            _progress?.Report(new WindowsLogged(index, said));
        }
    }

    private void Record(Slot slot, HistoryEntry entry)
    {
        slot.Done = true;
        Record(slot.Index, entry);
    }

    /// <param name="unusable">A maker's package failed a check (<see cref="HistoryEntry.UnusableIn"/>).</param>
    private void Fail(Slot slot, string message, Updater.Fetched? fetched = null, bool unusable = false) =>
        Record(slot, Updater.Entry(_history, slot.Item.Device, fetched?.Offer ?? slot.Item.Best!, fetched?.Source ?? slot.Item.Best!.Candidate.Source, null, InstallResult.Failed, message, _point, addon: slot.Item.AddonNames) with { UnusableIn = unusable ? ProductInfo.Version : null });

    private async Task<UpdateOutcome?> InstallAsync(CardSlot card)
    {
        if (card.Card.WillInstall && await RestoreStopAsync().ConfigureAwait(false) is { } stop)
        {
            return stop;
        }

        _ct.ThrowIfCancellationRequested();
        card.Done = true;

        // The card's own row first, then a row for each part and option.
        bool first = true;
        _windowsLog = card.Card.WillInstall ? _calls.WatchWindowsLog() : null;
        await card.Card.InstallAsync(_point, entry =>
        {
            Record(first ? card.Index : _next++, entry);
            first = false;
        }).ConfigureAwait(false);
        _windowsLog = null;
        _progress?.Report(new CardFinished(card.Index));

        // WHY at once: their drivers are in too, and the next install replaces the note that still names them (HistoryFile.BeginInstall).
        foreach (var other in _cards.Where(c => !c.Done && c.Card.GoesInWith == card.Card).ToList())
        {
            if (await InstallAsync(other).ConfigureAwait(false) is { } stopped)
            {
                return stopped;
            }
        }

        return null;
    }

    /// <summary>
    /// The package of <paramref name="slot"/> once it is downloaded, unpacked and checked for the device as the plan has it.
    /// Says at once when nothing came of it.
    /// </summary>
    private async Task<Checked> CheckWhenThereAsync(Slot slot)
    {
        try
        {
            var ready = await GetCheckedAsync(slot).ConfigureAwait(false);
            if ((ready.Error ?? ready.NotAnUpdate) is { } reason)
            {
                _progress?.Report(new NotGoingIn(slot.Index, reason));
            }

            return ready;
        }
        catch (Exception ex) when (!_background.IsCancellationRequested)
        {
            _progress?.Report(new NotGoingIn(slot.Index, FailureOf(ex)));
            throw;
        }
    }

    private static string FailureOf(Exception ex) => ex is OperationCanceledException ? "the download timed out" : ex.Message;

    private async Task<Checked> GetCheckedAsync(Slot slot)
    {
        var fetched = await slot.Download.ConfigureAwait(false);
        if (Refusal(slot, slot.Item.Device) is { } refusal)
        {
            return new Checked(fetched, slot.Item.Device, null, null, refusal);
        }

        await _checks.WaitAsync(_background).ConfigureAwait(false);
        try
        {
            // WHY not needed any more: it went in together with a device that shares its ID.
            return slot.Done ? new Checked(fetched, slot.Item.Device, null, null, null) : await Task.Run(() => Check(slot, fetched, slot.Item.Device), _background).ConfigureAwait(false);
        }
        finally
        {
            _checks.Release();
        }
    }

    private Checked Check(Slot slot, Updater.Fetched fetched, Device device)
    {
        _progress?.Report(new VerifyStarted(slot.Index));
        try
        {
            var (package, notAnUpdate) = _calls.Prepare(fetched, device, _background);
            if (package is not null)
            {
                // WHY Microsoft's WHQL signer for every package: whatever the source (catalog, PC maker, Acer pack, AMD's
                // chipset package), the INF that goes in must be covered by a catalog Microsoft signed; a maker's own
                // installer signature is checked on top of that before unpacking.
                _progress?.Report(new PackageVerified(slot.Index, Path.GetFileName(package.InfPath), ExpectedSigner.MicrosoftWhql.CommonName));
                _firstVerified.TrySetResult();
            }

            return new Checked(fetched, device, package, notAnUpdate, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_background.IsCancellationRequested)
        {
            // WHY every exception: one bad package must not end the run halfway; it gets its own entry and the rest go on.
            return new Checked(fetched, device, null, null, ex.Message, Unusable: ex is PackageVerificationException && fetched.Offer.Candidate.Download is not null);
        }
    }

    /// <summary>
    /// Why the device never gets a package this way, or null. WHY a second guard: the check already leaves graphics cards
    /// out, but one must never get an INF-only driver whatever list reaches the updater. The one exception is an Intel
    /// card from the graphics check: Intel's driver is such a package.
    /// </summary>
    private static string? Refusal(Slot slot, Device device) =>
        GpuDevices.IsGpu(device) && !(slot.Graphics && GpuDevices.From(device) is { Vendor: GpuVendor.Intel })
            ? "graphics cards are updated only with their vendor's package, not with a Windows driver package"
            : null;

    /// <summary>One package onto its device, and onto the others that share its ID. An outcome when the run stops instead.</summary>
    private async Task<UpdateOutcome?> InstallAsync(Slot slot)
    {
        Checked ready;
        try
        {
            ready = await slot.Ready.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !_ct.IsCancellationRequested)
        {
            // WHY every exception: drivers may already be installed by now, so one item's failure must not end the run.
            Fail(slot, FailureOf(ex));
            return null;
        }

        IReadOnlyList<Device> now;
        Device device;
        for (int check = 1; ; check++)
        {
            // WHY before the scan: making a restore point can take a minute, and the devices must be read right before the
            // install.
            if (ready.Package is not null && await RestoreStopAsync().ConfigureAwait(false) is { } stop)
            {
                return stop;
            }

            try
            {
                now = _calls.Scan();
            }
            catch (Win32Exception ex)
            {
                Fail(slot, ex.Message, ready.Fetched);
                return null;
            }

            // WHY a fresh scan: the package must fit the device as it is now, not as it was at check time (an earlier install
            // in this run may have changed it, too).
            if (DeviceMatch.Find(slot.Item.Device, now, _known) is not { } found)
            {
                if (slot.WaitedFor)
                {
                    Fail(slot, "the device is no longer present", ready.Fetched);
                }

                slot.Missing = !slot.WaitedFor;
                return null;
            }

            device = found;
            slot.Item = slot.Item with { Device = device };
            if (Refusal(slot, device) is { } refusal)
            {
                Fail(slot, refusal, ready.Fetched);
                return null;
            }

            if (!slot.Graphics && GpuPackageComponents.Find(now).Any(d => IsDevice(d, device.InstanceId)))
            {
                Fail(slot, "this device belongs to a graphics card's driver package and is not updated on its own", ready.Fetched);
                return null;
            }

            if (DeviceMatch.IsUnchanged(ready.Device, device))
            {
                break;
            }

            if (check > MaxChecks)
            {
                Fail(slot, "not installed: the device kept changing while its package was checked", ready.Fetched);
                return null;
            }

            // WHY everything above again afterwards: the check takes a while, and Windows may be making devices anew right now.
            ready = Check(slot, ready.Fetched!, device);
        }

        if (ready.Error is { } error)
        {
            Fail(slot, error, ready.Fetched, ready.Unusable);
            return null;
        }

        if (ready.Package is not { } package)
        {
            // WHY not a failure: nothing is wrong with the package; either the device's driver is already as new, or the
            // package has no driver of its own for it (the reason says which).
            Record(slot, Updater.Entry(_history, device, ready.Fetched!.Offer, ready.Fetched.Source, null, InstallResult.KeptCurrent, ready.NotAnUpdate, _point));
            return null;
        }

        var twins = Twins(slot, package, now);
        if (SharedIds.NotPlanned(slot.Item, package.Offer, now, [.. twins.Select(t => t.Item)]) is { Count: > 0 } others)
        {
            Fail(slot, SharedIds.Error(others.Count, package.Offer.MatchedId), ready.Fetched);
            return null;
        }

        // WHY again: checking a big package takes seconds, and Stop promises that only an install already running finishes.
        _ct.ThrowIfCancellationRequested();
        if (package.Extensions.Count > 0)
        {
            _progress?.Report(Started(slot, package));
            InstallExtensions(slot, package, ready.Fetched!.Source);
        }
        else
        {
            InstallDriver([slot, .. twins], package, ready.Fetched!.Source, now);
        }

        return null;
    }

    private UpdateEvent Started(Slot slot, VerifiedPackage package) => slot.Graphics
        ? new GpuInstallStarted(slot.Item.Device, package.Offer.Candidate.Version.ToString())
        : new InstallStarted(slot.Index, _next, slot.Item.Device, package.Offer.Candidate.Version, slot.Item.AddonNames);

    /// <summary>The other planned devices this very install puts the driver on, with their devices as they are now.</summary>
    private List<Slot> Twins(Slot slot, VerifiedPackage package, IReadOnlyList<Device> now)
    {
        var twins = new List<Slot>();
        foreach (var other in _slots.Where(s => s is { Done: false } && s != slot && s.Item.MissingAddons.Count == 0))
        {
            if (now.FirstOrDefault(d => IsDevice(d, other.Item.Device.InstanceId)) is { } device
                && other.Item with { Device = device } is var item
                && Refusal(other, device) is null
                && SharedIds.Together(slot.Item, package.Offer.MatchedId, [item]).Count > 0)
            {
                other.Item = item;
                twins.Add(other);
            }
        }

        return twins;
    }

    /// <param name="slots">The device the package was checked for, then the ones that share its ID.</param>
    private void InstallDriver(IReadOnlyList<Slot> slots, VerifiedPackage package, string source, IReadOnlyList<Device> now)
    {
        var version = package.Offer.Candidate.Version;
        var ids = new List<string>();
        var backups = new List<string?>();
        foreach (var slot in slots)
        {
            _progress?.Report(Started(slot, package));
            ids.Add(_history.Current.NewId(DateTimeOffset.Now, ids));
        }

        HistoryEntry EntryOf(int i, InstallResult result, string? message) =>
            Updater.Entry(_history, slots[i].Item.Device, i == 0 ? package.Offer : slots[i].Item.Best! with { Candidate = package.Offer.Candidate }, source, backups.ElementAtOrDefault(i), result, message, _point, ids[i]) with { Signer = ExpectedSigner.MicrosoftWhql.CommonName };

        try
        {
            for (int i = 0; i < slots.Count; i++)
            {
                backups.Add(_calls.Backup(slots[i].Item.Device, ids[i]));
            }

            _history.BeginInstall([.. slots.Select((_, i) => EntryOf(i, InstallResult.Failed, null))]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // WHY skip: without a backup there would be no way back for this device.
            backups.Clear();
            for (int i = 0; i < slots.Count; i++)
            {
                Record(slots[i], EntryOf(i, InstallResult.Failed, $"backup failed, not installed: {ex.Message}"));
            }

            return;
        }

        // WHY before the driver: Windows applies the extension INFs and components it finds in the driver store while it
        // installs the device. WHY a failure here doesn't stop the install: the driver works without its add-ons.
        _windowsLog = _calls.WatchWindowsLog();
        var notStaged = StageAddons(slots[0].Index, package);
        var attempt = _calls.Update(package.Offer.MatchedId, package.InfPath, now);
        bool waited = false;
        for (int i = 0; i < slots.Count; i++)
        {
            var device = slots[i].Item.Device;
            Device? after;
            try
            {
                after = After(device, attempt, version, ref waited);
            }
            catch (Win32Exception ex)
            {
                // WHY keep the backup in the entry: Windows may have installed the driver, and the way back must stay.
                Record(slots[i], EntryOf(i, InstallResult.Failed, $"the device could not be checked after the install: {ex.Message}"));
                continue;
            }

            var (result, message) = Updater.InfResult(attempt, version, after);
            if (i > 0 && result == InstallResult.Failed && attempt.Outcome == InstallOutcome.Installed && after is not null && after.Driver == device.Driver)
            {
                // WHY not a failure: the call went well for the first device, and Windows left this one alone on purpose.
                (result, message) = Updater.InfResult(new InstallAttempt(InstallOutcome.NotBetter, false, null), version, after);
            }

            if (result == InstallResult.Installed)
            {
                message = GpuUpdater.ProblemAfterInstall(device, after);
            }

            if (i == 0 && attempt.Outcome == InstallOutcome.NotBetter)
            {
                InstallExtensionsAlone(device, package, notStaged);
            }

            string offered = slots[i].Item.Best!.Candidate.Version.ToString();
            Record(slots[i], EntryOf(i, result, WithNotes(message, i == 0 ? notStaged : [])) with
            {
                // WHY the ID it has now: Windows may have made the device anew, and a rollback looks for it by this ID.
                DeviceInstanceId = after?.InstanceId ?? device.InstanceId,
                OfferedVersion = offered == version.ToString() ? null : offered,
            });
        }

        _windowsLog = null;
    }

    /// <summary>
    /// The device after an install. WHY only it is read at first: a scan of all devices takes a hundred times as long. When
    /// it is not there or does not run the new driver yet, Windows gets time to finish and it is looked for among all.
    /// </summary>
    private Device? After(Device before, InstallAttempt attempt, DriverVersion version, ref bool waited)
    {
        var after = _calls.Find(before.InstanceId);
        if (attempt is not { Outcome: InstallOutcome.Installed, RebootRequired: false } || DriverVersion.ParseOrNull(after?.Driver?.Version) == version)
        {
            return after;
        }

        if (!waited)
        {
            _calls.WaitForInstalls();
            waited = true;
        }

        return DeviceMatch.Find(before, _calls.Scan(), _known);
    }

    /// <summary>
    /// WHY: the device keeps its driver, so nothing else would apply the add-ons that are in the store now, and the next
    /// restore would offer the same driver again, not them.
    /// </summary>
    private void InstallExtensionsAlone(Device device, VerifiedPackage package, List<string> notes)
    {
        foreach (var (inf, offer) in package.DriverExtensions)
        {
            var (addon, why) = InstallExtension(device, inf, offer);
            if (addon is InstallResult.Installed or InstallResult.RebootRequired)
            {
                notes.Add($"its add-on {Path.GetFileName(inf)} was installed" + (addon == InstallResult.RebootRequired ? ", restart Windows to finish" : ""));
            }

            if (why is not null && why != Updater.HasAddon)
            {
                notes.Add($"{Path.GetFileName(inf)}: {why}");
            }
        }
    }

    private static string? WithNotes(string? message, List<string> notes) =>
        notes.Count == 0 ? message : string.Join("; ", notes.Prepend(message).OfType<string>());

    /// <summary>Puts the add-ons into the driver store; returns what went wrong.</summary>
    private List<string> StageAddons(int index, VerifiedPackage package)
    {
        var problems = new List<string>();
        foreach (var (inf, reason) in package.UnusableAddons)
        {
            _progress?.Report(new AddonStaged(index, inf, reason));
            problems.Add($"the add-on {inf} was not restored: {reason}");
        }

        foreach (string addon in package.AddonInfs)
        {
            string? error = _calls.Stage(addon);
            _progress?.Report(new AddonStaged(index, Path.GetFileName(addon), error));
            if (error is not null)
            {
                problems.Add($"Windows did not accept the add-on {Path.GetFileName(addon)}: {error}");
            }
        }

        return problems;
    }

    /// <summary>
    /// Extension INFs on top of a driver that stays. WHY no driver backup: the driver does not change, and the restore point
    /// undoes the rest.
    /// </summary>
    private void InstallExtensions(Slot slot, VerifiedPackage package, string source)
    {
        var check = slot.Item;

        // WHY the components first: an extension INF can create them, and Windows then looks for their drivers.
        _windowsLog = _calls.WatchWindowsLog();
        var problems = StageAddons(slot.Index, package);
        var results = new List<InstallResult>();
        foreach (var (inf, offer) in package.Extensions)
        {
            var (result, message) = InstallExtension(check.Device, inf, offer);
            results.Add(result);
            if (message is not null)
            {
                problems.Add($"{Path.GetFileName(inf)}: {message}");
            }
        }

        // WHY the worst one: an entry that says "installed" must not hide an add-on that is still missing.
        var worst = package.Extensions.Count < check.MissingAddons.Count || results.Contains(InstallResult.Failed) ? InstallResult.Failed
            : results.Contains(InstallResult.RebootRequired) ? InstallResult.RebootRequired
            : results.Contains(InstallResult.Installed) ? InstallResult.Installed
            : InstallResult.KeptCurrent;
        if (worst == InstallResult.Failed && results.Contains(InstallResult.RebootRequired))
        {
            problems.Add("restart Windows to finish the add-on that was installed");
        }

        Record(slot, Updater.Entry(_history, check.Device, package.Offer, source, null, worst, WithNotes(null, problems), _point, addon: check.AddonNames) with { Signer = ExpectedSigner.MicrosoftWhql.CommonName });
        _windowsLog = null;
    }

    /// <summary>One extension INF, also onto other devices it fits: Windows offers no call for a single device.</summary>
    private (InstallResult Result, string? Message) InstallExtension(Device device, string inf, DriverOffer offer)
    {
        if (TryScan() is not { } before)
        {
            return (InstallResult.Failed, "not installed: the devices could not be read");
        }

        bool Planned(Device d) => _slots.Any(s => IsDevice(d, s.Item.Device.InstanceId));

        // WHY refused: storage controllers are only changed when the user picks them by hand.
        if (MissingAddons.StorageControllersChangedBy(offer, device, before).FirstOrDefault(d => !Planned(d)) is { } storage)
        {
            return (InstallResult.Failed, $"not installed: it would also change the storage controller {storage.DisplayName}, which was not selected");
        }

        var attempt = _calls.InstallExtension(offer, inf);
        _addonRestart |= attempt.Outcome == InstallOutcome.Installed && attempt.RebootRequired;
        var after = attempt.Outcome == InstallOutcome.Installed ? TryScan() : null;
        var (result, message) = Updater.ExtensionResult(attempt, offer, device.InstanceId, before, after, _calls.RecordsAddons);
        var others = (after ?? []).Where(d => !Planned(d) && Updater.GotNow(before, d, offer)).Select(d => d.DisplayName).ToList();
        return others.Count == 0 ? (result, message) : (result, WithNotes(message, [$"Windows also added it to {string.Join(", ", others)}"]));
    }

    private IReadOnlyList<Device>? TryScan()
    {
        try
        {
            return _calls.Scan();
        }
        catch (Win32Exception)
        {
            return null;
        }
    }

    private static bool IsDevice(Device device, string instanceId) => string.Equals(device.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase);
}

/// <summary>A graphics card that is installed in a run with its maker's package (<see cref="GpuCardInstall"/>).</summary>
internal interface ICardInstall
{
    /// <summary>Done when the package is downloaded and checked, or known not to go in. Never faults.</summary>
    Task Ready { get; }

    /// <summary>Whether <see cref="InstallAsync"/> will install something; known once <see cref="Ready"/> is done.</summary>
    bool WillInstall { get; }

    /// <summary>The card whose install puts the driver on this one too; null for one with an install of its own.</summary>
    ICardInstall? GoesInWith => null;

    /// <summary>Installs the package, or only records why not: at least one entry, the card's own first.</summary>
    Task InstallAsync(RestorePointHandle? point, Action<HistoryEntry> record);

    /// <summary>The entry of a card the run did not get to.</summary>
    HistoryEntry NotInstalled(string reason, RestorePointHandle? point);

    /// <summary>
    /// The entry of another card without a row of its own that is the reason why nothing goes in; null when there is none. WHY also
    /// for a run that was stopped: the next check reads it, and would otherwise download 1 GB for the same answer.
    /// </summary>
    HistoryEntry? OtherNotInstalled(RestorePointHandle? point) => null;
}

/// <summary>The work a run finds at its end.</summary>
/// <param name="HasUnchecked">The check did not get to every device, so there is something to look for even when nothing was installed.</param>
/// <param name="Find">
/// The drivers for devices that appeared or changed, or were not looked up yet; gets what was planned (with the instance ID
/// each device had in the plan) and what came of it.
/// </param>
/// <param name="Download">Starts the downloads of what was found; the number is the first one's row.</param>
internal sealed record MoreWork(
    bool HasUnchecked,
    Func<IReadOnlyList<(string PlannedId, DeviceUpdateCheck Item)>, IReadOnlyList<HistoryEntry>, CancellationToken, Task<IReadOnlyList<DeviceUpdateCheck>>> Find,
    Func<IReadOnlyList<DeviceUpdateCheck>, int, DownloadRun<Updater.Fetched>> Download);
