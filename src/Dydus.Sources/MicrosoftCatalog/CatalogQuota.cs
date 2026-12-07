using System.Globalization;
using Dydus.Core;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// Client-side mirror of the catalog's request quota, so DYDUŚ never runs into it. WHY: measured
/// 2026-11-29, the catalog allows about 19 requests in a ~270 s sliding window per client; past that it
/// answers every request with a "busy" page for minutes, and those busy answers count against the quota
/// too, so retrying only keeps the block alive. 18 per 5 minutes leaves a margin on both numbers.
/// Request times are kept on disk so two checks in a row share one budget.
/// </summary>
public sealed class CatalogQuota
{
    public const int MaxRequests = 18;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a URL that got the busy page twice in a row is left out. The same as the response cache's
    /// lifetime: after that the catalog gets one more chance.
    /// </summary>
    public static readonly TimeSpan SkipDuration = TimeSpan.FromHours(24);

    /// <summary>The state file holds at most a few dozen short lines; anything bigger is not ours.</summary>
    private const long MaxFileBytes = 64 * 1024;

    /// <summary>Keeps the state file far below <see cref="MaxFileBytes"/> (URLs are ~150 characters).</summary>
    private const int MaxSkippedUrls = 100;

    private readonly string? _path;
    private readonly Func<DateTime> _utcNow;
    private readonly Lock _lock = new();
    private readonly List<DateTime> _starts = [];
    private readonly Dictionary<string, DateTime> _skippedUntil = new(StringComparer.Ordinal);
    private DateTime _blockedUntil = DateTime.MinValue;
    private string? _lastBusyUrl;
    private DateTime _lastBusyAt = DateTime.MinValue;

    /// <param name="path">State file, or null to keep the state in memory only.</param>
    /// <param name="utcNow">Clock, for tests.</param>
    public CatalogQuota(string? path = null, Func<DateTime>? utcNow = null)
    {
        _path = path;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        Load();
    }

    /// <summary><c>%LOCALAPPDATA%\DYDUŚ\cache\microsoft-catalog-quota.txt</c>.</summary>
    public static CatalogQuota Default() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dydus", "cache", "microsoft-catalog-quota.txt"));

    /// <summary>Requests that can still be sent right now without waiting.</summary>
    public int Remaining
    {
        get
        {
            lock (_lock)
            {
                var now = _utcNow();
                Prune(now);
                return now < _blockedUntil ? 0 : MaxRequests - _starts.Count;
            }
        }
    }

    /// <summary>
    /// How long until the whole budget is free again: every recorded request has left the window and no busy block
    /// holds. Zero when it is free now. WHY the whole budget and not the next free request: a check that waits should
    /// get a full window's worth of devices done, not one request.
    /// </summary>
    public TimeSpan UntilFull
    {
        get
        {
            lock (_lock)
            {
                var now = _utcNow();
                Prune(now);
                var free = _starts.Count == 0 ? now : _starts.Max() + Window;
                if (_blockedUntil > free)
                {
                    free = _blockedUntil;
                }

                // WHY capped: after the clock was set back, a recorded request or busy block can lie up to a window
                // in the future, and the wait must still not be longer than one window.
                if (free > now + Window)
                {
                    free = now + Window;
                }

                return free > now ? free - now : TimeSpan.Zero;
            }
        }
    }

    /// <summary>
    /// How long until <see cref="TryTake"/> can succeed again: the oldest request that keeps the budget full leaves the
    /// window, and no busy block holds. Zero when a request can be sent now. Never longer than one window.
    /// </summary>
    public TimeSpan UntilNext
    {
        get
        {
            lock (_lock)
            {
                var now = _utcNow();
                Prune(now);
                var free = now;
                if (_starts.Count >= MaxRequests)
                {
                    free = _starts.Order().ElementAt(_starts.Count - MaxRequests) + Window;
                }

                if (_blockedUntil > free)
                {
                    free = _blockedUntil;
                }

                // WHY capped: as in UntilFull, a clock set back must not make the wait longer than one window.
                if (free > now + Window)
                {
                    free = now + Window;
                }

                return free > now ? free - now : TimeSpan.Zero;
            }
        }
    }

    /// <summary>Records one request about to be sent, or returns false when the budget is used up.</summary>
    public bool TryTake()
    {
        lock (_lock)
        {
            var now = _utcNow();
            Prune(now);
            if (now < _blockedUntil || _starts.Count >= MaxRequests)
            {
                return false;
            }

            _starts.Add(now);
            Save();
            return true;
        }
    }

    /// <summary>
    /// The catalog answered "busy": send nothing for a full window. With <paramref name="url"/>, also
    /// remembers which request got it.
    /// WHY: some queries get the busy page every time, whatever the load (IDs with braces do). A busy page is
    /// never cached and the devices are always checked in the same order, so such a query would stop every
    /// run at the same device and the devices after it would never be checked. When the same URL gets the
    /// busy page on two tries in a row, it is skipped for <see cref="SkipDuration"/>.
    /// </summary>
    /// <returns>True when <paramref name="url"/> is skipped from now on.</returns>
    public bool MarkBusy(string? url = null)
    {
        lock (_lock)
        {
            var now = _utcNow();
            _blockedUntil = now + Window;
            bool skip = false;
            if (url is not null)
            {
                skip = url == _lastBusyUrl && now - _lastBusyAt < SkipDuration;
                if (skip)
                {
                    _skippedUntil[url] = now + SkipDuration;
                    _lastBusyUrl = null;
                }
                else
                {
                    _lastBusyUrl = url;
                    _lastBusyAt = now;
                }
            }

            Prune(now);
            Save();
            return skip;
        }
    }

    /// <summary>Leaves <paramref name="url"/> out for <see cref="SkipDuration"/>, e.g. a page the catalog no longer serves.</summary>
    public void Skip(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        lock (_lock)
        {
            var now = _utcNow();
            _skippedUntil[url] = now + SkipDuration;
            Prune(now);
            Save();
        }
    }

    /// <summary>A real answer for <paramref name="url"/>: an earlier busy page for it no longer counts toward a skip.</summary>
    public void MarkAnswered(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        lock (_lock)
        {
            if (url == _lastBusyUrl)
            {
                _lastBusyUrl = null;
                Save();
            }
        }
    }

    /// <summary>Whether <paramref name="url"/> got the busy page twice in a row and is left out for now.</summary>
    public bool IsSkipped(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        lock (_lock)
        {
            var now = _utcNow();
            Prune(now);
            return _skippedUntil.ContainsKey(url);
        }
    }

    private void Prune(DateTime now)
    {
        // WHY also drop future entries: a clock set back must not lock the catalog out until it catches up.
        _starts.RemoveAll(t => now - t >= Window || t > now + Window);

        foreach (var (url, until) in _skippedUntil.ToList())
        {
            if (until <= now || until > now + SkipDuration)
            {
                _skippedUntil.Remove(url);
            }
        }

        while (_skippedUntil.Count > MaxSkippedUrls)
        {
            _skippedUntil.Remove(_skippedUntil.MinBy(e => e.Value).Key);
        }

        if (_lastBusyUrl is not null && (now - _lastBusyAt >= SkipDuration || _lastBusyAt > now + Window))
        {
            _lastBusyUrl = null;
        }
    }

    private void Load()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            // Through UserProfile: the file is in the user's profile, see there.
            string[]? read = UserProfile.Run(() =>
            {
                var info = new FileInfo(_path);
                return !info.Exists || info.Length > MaxFileBytes ? null : File.ReadAllLines(_path);
            });
            if (read is null)
            {
                return;
            }

            foreach (string line in read)
            {
                // "<kind> <ticks>" or "<kind> <ticks> <url>"; catalog URLs are escaped and contain no spaces.
                string[] parts = line.Split(' ', 3);
                if (parts.Length < 2 || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks)
                    || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                {
                    continue;
                }

                var time = new DateTime(ticks, DateTimeKind.Utc);
                string? url = parts.Length == 3 && IsCatalogUrl(parts[2]) ? parts[2] : null;
                switch (parts[0])
                {
                    case "request":
                        _starts.Add(time);
                        break;
                    case "blocked-until":
                        _blockedUntil = time;
                        break;
                    case "busy-url" when url is not null:
                        _lastBusyUrl = url;
                        _lastBusyAt = time;
                        break;
                    case "skip-until" when url is not null:
                        _skippedUntil[url] = time;
                        break;
                }
            }

            var now = _utcNow();
            Prune(now);
            if (_blockedUntil > now + Window)
            {
                _blockedUntil = DateTime.MinValue;
            }
        }
        catch (IOException)
        {
            // Unreadable state: start with a full budget. The catalog's busy page is still handled.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static bool IsCatalogUrl(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && string.Equals(uri.Host, CatalogClient.Host, StringComparison.OrdinalIgnoreCase);

    private void Save()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            var lines = _starts.Select(t => string.Create(CultureInfo.InvariantCulture, $"request {t.Ticks}"))
                .Append(string.Create(CultureInfo.InvariantCulture, $"blocked-until {_blockedUntil.Ticks}"))
                .Concat(_skippedUntil.Select(e => string.Create(CultureInfo.InvariantCulture, $"skip-until {e.Value.Ticks} {e.Key}")));
            if (_lastBusyUrl is not null)
            {
                lines = lines.Append(string.Create(CultureInfo.InvariantCulture, $"busy-url {_lastBusyAt.Ticks} {_lastBusyUrl}"));
            }

            string path = _path;
            UserProfile.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllLines(temp, lines);
                File.Move(temp, path, overwrite: true);
            });
        }
        catch (IOException)
        {
            // Not saved: only the next run's budget is less accurate.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
