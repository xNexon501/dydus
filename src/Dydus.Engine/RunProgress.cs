using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Engine;

/// <summary>What a run is doing, or what holds it up: the one thing its status line names.</summary>
public enum RunPhase
{
    /// <summary>Downloading and checking packages.</summary>
    Working,
    Installing,

    /// <summary>Changing the options of a graphics card.</summary>
    Options,

    /// <summary>Installing AMD Software, which takes longer than all options together.</summary>
    App,

    /// <summary>A package is ready, but nothing goes in before there is a restore point.</summary>
    RestorePoint,

    /// <summary>The Microsoft Update Catalog asked to slow down, and nothing else is going on.</summary>
    CatalogBusy,
    WaitingForDevices,
    LookingForMore,
    Ending,
}

/// <summary>What the time of a run goes to. Several can go on at once.</summary>
public enum RunActivity
{
    Lookup,
    Downloading,
    Copying,
    Checking,
    Installing,
    RestorePoint,

    /// <summary>System Restore is off; the user is asked.</summary>
    Question,
    Catalog,
    Devices,
    Looking,
    Ending,
}

/// <summary>A run in numbers, as it is at one moment.</summary>
/// <param name="Done">Drivers with a result, whatever it is.</param>
/// <param name="Count">Drivers of the run; it grows when the run finds more.</param>
/// <param name="Share">How far the run is, 0 to 1: half of it is the download, half the drivers that are done. Never goes back.</param>
/// <param name="TotalBytes">The size of all downloads; null while one of them is not known, and when there are none.</param>
/// <param name="BytesPerSecond">The speed of the last seconds; null when nothing is downloaded now.</param>
/// <param name="Installing">The rows being installed: one, or several that share a driver.</param>
/// <param name="CatalogWait">How long the busy catalog is still left alone.</param>
public sealed record RunNumbers(
    RunPhase Phase,
    int Done,
    int Count,
    double Share,
    long Bytes,
    long? TotalBytes,
    long? BytesPerSecond,
    IReadOnlyList<int> Installing,
    TimeSpan InstallTime,
    TimeSpan CatalogWait,
    TimeSpan Elapsed);

/// <summary>What the time of a run went to.</summary>
/// <param name="Parts">What took part of it. They add up to more than the run when things went on side by side.</param>
/// <param name="Idle">The time nothing was going on: whatever is here, the run waited for no reason it knows.</param>
/// <param name="Bytes">What was downloaded.</param>
public sealed record RunTimes(IReadOnlyList<(RunActivity Activity, TimeSpan Time)> Parts, TimeSpan Idle, long Bytes);

/// <summary>
/// Turns the events of a run into the numbers its screen shows (<see cref="Read"/>) and the durations its log ends with
/// (<see cref="Times"/>). Only what was measured is in there. Not thread-safe: the app feeds and reads it on its UI thread.
/// </summary>
public sealed class RunProgress
{
    /// <summary>WHY a few seconds: a shorter one makes the speed jump with every file, a longer one lags behind.</summary>
    private static readonly TimeSpan _speedWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan _minSpeedWindow = TimeSpan.FromSeconds(1);

    /// <summary>A file to download. Items whose offers are the same package have one together.</summary>
    private sealed class Download
    {
        public long? Total { get; set; }

        public long Bytes { get; set; }
    }

    private sealed class Item
    {
        /// <summary>What it downloads or still may; null once that is over.</summary>
        public Download? File { get; set; }

        public bool LookingUp { get; set; }

        public bool Downloading { get; set; }

        public bool Copying { get; set; }

        public bool Checking { get; set; }

        public bool Ready { get; set; }

        public bool Done { get; set; }
    }

    private readonly TimeProvider _time;
    private readonly long _startedAt;
    private readonly Dictionary<int, Item> _items = [];
    private readonly HashSet<Download> _files = [];
    private readonly Dictionary<string, Download> _byPackage = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _cards = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan[] _times = new TimeSpan[Enum.GetValues<RunActivity>().Length];
    private readonly Queue<(TimeSpan At, long Bytes)> _samples = new();
    private readonly List<int> _installing = [];
    private readonly HashSet<int> _missing = [];

    private int? _lastCard;
    private TimeSpan _idle;
    private TimeSpan _last;
    private TimeSpan _installStarted;
    private TimeSpan _catalogUntil;
    private double _share;
    private bool _restorePoint;
    private bool _question;
    private bool _options;
    private bool _app;
    private bool _looking;
    private bool _ending;

    /// <param name="cards">Their rows come right after the plan's.</param>
    /// <param name="downloads">False when the packages are here already (a folder, an unpacked driver pack).</param>
    public RunProgress(IReadOnlyList<DeviceUpdateCheck> plan, IReadOnlyList<CardPlan> cards, bool downloads = true, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(cards);
        _time = time ?? TimeProvider.System;
        _startedAt = _time.GetTimestamp();
        Downloads = downloads;
        AddItems(0, plan);
        foreach (var card in cards)
        {
            int row = _items.Count;
            _items[row] = new Item { File = downloads ? NewFile(card.Check.Offer!.SizeBytes) : null };
            _cards[card.Check.Gpu.Device.InstanceId] = row;
        }
    }

    /// <summary>False when the packages were here already, so nothing of the plan is downloaded.</summary>
    public bool Downloads { get; }

    private TimeSpan Elapsed => _time.GetElapsedTime(_startedAt);

    public void Add(UpdateEvent e)
    {
        PassTime();
        switch (e)
        {
            case LookupStarted l:
                ItemAt(l.Index).LookingUp = true;
                break;
            case DownloadQueued q:
                ItemAt(q.Index).LookingUp = false;
                if (ItemAt(q.Index).File is { Total: null } known)
                {
                    known.Total = q.Bytes;
                }

                break;
            case DownloadStarted d:
                Start(ItemAt(d.Index));
                break;
            case DownloadJoined j:
                // The one that downloads it counts it.
                Leave(ItemAt(j.Index));
                break;
            case DownloadProgressed p when ItemAt(p.Index) is { File: { } file, Downloading: true }:
                (file.Bytes, file.Total) = (p.Progress.Bytes, p.Progress.TotalBytes ?? file.Total);
                break;
            case DownloadFinished f:
                if (!f.Shared && ItemAt(f.Index).File is { } whole)
                {
                    whole.Bytes = f.Bytes;
                }

                Leave(ItemAt(f.Index));
                break;
            case CopyStarted c:
                ItemAt(c.Index).Copying = true;
                break;
            case CopyFinished c:
                ItemAt(c.Index).Copying = false;
                break;
            case CatalogBusyWait q:
                _catalogUntil = Max(_catalogUntil, _last + q.Wait);
                break;
            case VerifyStarted v:
                var item = ItemAt(v.Index);
                Leave(item);
                (item.Checking, item.Ready) = (true, false);
                if (_missing.Contains(v.Index))
                {
                    _missing.Clear();
                }

                break;
            case PackageVerified v:
                (ItemAt(v.Index).Checking, ItemAt(v.Index).Ready) = (false, true);
                break;
            case NotGoingIn n:
                Stop(ItemAt(n.Index));
                break;
            case RestorePointStarted or RestorePointTurningOn:
                (_restorePoint, _question) = (true, false);
                break;
            case RestorePointAsked:
                (_restorePoint, _question) = (false, true);
                break;
            case RestorePointOff or RestorePointReady or RestorePointReused or RestorePointSkipped:
                (_restorePoint, _question) = (false, false);
                break;
            case InstallStarted s:
                StartInstall(s.Index);
                break;

            // The audio driver of an AMD package is part of the card that was installed last.
            case GpuInstallStarted s when CardRow(s.Device) is { } card:
                _lastCard = card;
                StartInstall(card);
                break;
            case GpuOptionsStarted:
                _installing.Clear();
                _options = true;
                break;
            case GpuAppInstallStarted:
                _installing.Clear();
                _app = true;
                break;
            case CardFinished:
                _installing.Clear();
                (_options, _app) = (false, false);
                break;
            case WaitingForDevices w:
                _missing.UnionWith(w.Indices);
                break;
            case LookingForMore:
                _missing.Clear();
                _looking = true;
                break;
            case LookingFailed:
                _looking = false;
                break;
            case MoreFound m:
                _looking = false;
                AddItems(m.FirstIndex, m.Items);
                break;
            case EntryRecorded r:
                Record(r);
                break;
            case RunEnding:
                End();
                break;
        }
    }

    public RunNumbers Read()
    {
        PassTime();
        int done = _items.Values.Count(i => i.Done);
        long bytes = _files.Sum(f => f.Bytes);
        bool known = _files.All(f => f.Total is not null);
        long total = _files.Sum(f => f.Total ?? 0);
        double doneShare = _items.Count == 0 ? 0 : (double)done / _items.Count;

        // WHY by files while a size is missing: the bytes of the known ones alone would look like nearly everything.
        double share = _files.Count == 0 || (known && total == 0) ? doneShare
            : ((known ? (double)bytes / total : _files.Average(ShareOf)) + doneShare) / 2;

        // WHY never back: a run that finds more, or a file whose size becomes known, makes the whole bigger; a bar that
        // moves back looks like something was lost.
        _share = Math.Clamp(Math.Max(_share, share), 0, 1);
        return new RunNumbers(
            Phase(),
            done,
            _items.Count,
            _share,
            bytes,
            total == 0 || !known ? null : total,
            Speed(bytes),
            [.. _installing],
            _installing.Count > 0 ? _last - _installStarted : TimeSpan.Zero,
            Max(_catalogUntil - _last, TimeSpan.Zero),
            _last);
    }

    public RunTimes Times()
    {
        PassTime();
        return new RunTimes(
            [.. Enum.GetValues<RunActivity>().Select(a => (a, _times[(int)a])).Where(p => p.Item2 >= TimeSpan.FromMilliseconds(50))],
            _idle,
            _files.Sum(f => f.Bytes));
    }

    private static double ShareOf(Download file) => file.Total switch
    {
        null => 0,
        0 => 1,
        { } total => (double)file.Bytes / total,
    };

    private RunPhase Phase() =>
        _ending ? RunPhase.Ending
        : _installing.Count > 0 ? RunPhase.Installing
        : _app ? RunPhase.App
        : _options ? RunPhase.Options
        : _looking ? RunPhase.LookingForMore
        : (_restorePoint || _question) && _items.Values.Any(i => i is { Ready: true, Done: false }) ? RunPhase.RestorePoint
        : _catalogUntil > _last && !_items.Values.Any(i => i.Downloading || i.Checking) ? RunPhase.CatalogBusy
        : _missing.Count > 0 ? RunPhase.WaitingForDevices
        : RunPhase.Working;

    private bool IsOn(RunActivity activity) => activity switch
    {
        RunActivity.Lookup => _items.Values.Any(i => i.LookingUp),
        RunActivity.Downloading => _items.Values.Any(i => i.Downloading),
        RunActivity.Copying => _items.Values.Any(i => i.Copying),
        RunActivity.Checking => _items.Values.Any(i => i.Checking),
        RunActivity.Installing => _installing.Count > 0 || _options || _app,
        RunActivity.RestorePoint => _restorePoint,
        RunActivity.Question => _question,
        RunActivity.Devices => _missing.Count > 0,
        RunActivity.Looking => _looking,
        RunActivity.Ending => _ending,
        _ => false,
    };

    /// <summary>Adds the time since the last event to everything that was going on.</summary>
    private void PassTime()
    {
        var now = Elapsed;
        var passed = now - _last;
        if (passed <= TimeSpan.Zero)
        {
            return;
        }

        // WHY apart: this wait ends by itself, without an event.
        var catalog = Max(Min(_catalogUntil, now) - _last, TimeSpan.Zero);
        _times[(int)RunActivity.Catalog] += catalog;
        bool any = false;
        foreach (var activity in Enum.GetValues<RunActivity>().Where(IsOn))
        {
            _times[(int)activity] += passed;
            any = true;
        }

        if (!any)
        {
            _idle += passed - catalog;
        }

        _last = now;
    }

    private void AddItems(int first, IReadOnlyList<DeviceUpdateCheck> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            var candidate = items[i].Best?.Candidate;
            Download? file = null;

            // AMD's chipset package was downloaded and unpacked by the check.
            if (Downloads && candidate is not null && !AmdChipset.IsFrom(candidate))
            {
                string package = $"{candidate.Source}|{candidate.Id}";
                if (!_byPackage.TryGetValue(package, out file))
                {
                    _byPackage[package] = file = NewFile(candidate.SizeBytes);
                }
            }

            _items[first + i] = new Item { File = file };
        }
    }

    private Download NewFile(long? size)
    {
        var file = new Download { Total = size };
        _files.Add(file);
        return file;
    }

    /// <summary>WHY made when it is not there: an event about a row nobody planned must not end the run's screen.</summary>
    private Item ItemAt(int index)
    {
        if (!_items.TryGetValue(index, out var item))
        {
            _items[index] = item = new Item();
        }

        return item;
    }

    private void Start(Item item)
    {
        // WHY a file of its own then: two items with the same package do download it twice when its source names no hash.
        var planned = item.File;
        if (planned is null || planned.Bytes > 0 || _items.Values.Any(o => o != item && o.Downloading && o.File == planned))
        {
            item.File = NewFile(planned?.Total);
            Settle(planned);
        }

        item.Downloading = true;
    }

    /// <summary>The item's download is over, or it has none of its own.</summary>
    private void Leave(Item item)
    {
        var file = item.File;
        (item.File, item.LookingUp, item.Downloading, item.Copying) = (null, false, false, false);
        Settle(file);
    }

    /// <summary>What is missing of a file nobody downloads any more does not come.</summary>
    private void Settle(Download? file)
    {
        if (file is not null && !_items.Values.Any(o => o.File == file))
        {
            file.Total = file.Bytes;
        }
    }

    private void Stop(Item item)
    {
        Leave(item);
        (item.Checking, item.Ready) = (false, false);
    }

    private void StartInstall(int index)
    {
        _missing.Clear();
        if (_installing.Count == 0)
        {
            _installStarted = _last;
        }

        if (!_installing.Contains(index))
        {
            _installing.Add(index);
        }
    }

    private int? CardRow(Device device) =>
        _cards.TryGetValue(device.InstanceId, out int row) ? row : _lastCard;

    private void Record(EntryRecorded recorded)
    {
        // WHY all of them: this row was none of those that were announced, so it is the audio driver of a card.
        if (!_installing.Remove(recorded.Index))
        {
            _installing.Clear();
        }

        _missing.Clear();
        if (recorded.Entry.Option is not null)
        {
            return;
        }

        var item = ItemAt(recorded.Index);
        Stop(item);
        item.Done = true;
    }

    private void End()
    {
        foreach (var item in _items.Values)
        {
            Stop(item);
        }

        _installing.Clear();
        _missing.Clear();
        _catalogUntil = TimeSpan.Zero;
        (_restorePoint, _question, _options, _app, _looking, _ending) = (false, false, false, false, false, true);
    }

    private long? Speed(long bytes)
    {
        if (!_items.Values.Any(i => i.Downloading))
        {
            _samples.Clear();
            return null;
        }

        // A server that sends a file again from its start takes bytes back.
        if (_samples.Count > 0 && bytes < _samples.Last().Bytes)
        {
            _samples.Clear();
        }

        _samples.Enqueue((_last, bytes));
        while (_samples.Count > 2 && _last - _samples.Peek().At > _speedWindow)
        {
            _samples.Dequeue();
        }

        var (at, before) = _samples.Peek();
        var window = _last - at;
        return window < _minSpeedWindow ? null : (long)((bytes - before) / window.TotalSeconds);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
