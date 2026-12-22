using System.Globalization;
using Dydus.Core;

namespace Dydus.Sources.MicrosoftCatalog;

/// <summary>
/// What DYDUŚ remembers about the Microsoft Update Catalog asking it to slow down. The catalog's address stands for
/// about ten servers, each with its own count of requests per client (measured 2026-12-22), so one "busy" page only
/// means "ask again on another connection" (<see cref="CatalogClient"/> does that). Two things are kept here, on disk
/// so the next check knows them too: a block, when no server answers any more, and requests that never get an answer.
/// </summary>
public sealed class CatalogPace
{
    /// <summary>How long nothing is sent once every server is busy. A server's own count covers about 270 s (measured 2026-11-29).</summary>
    public static readonly TimeSpan BlockDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long a request that stayed busy in two rounds is left out. The same as the response cache's lifetime:
    /// after that the catalog gets one more chance.
    /// </summary>
    public static readonly TimeSpan SkipDuration = TimeSpan.FromHours(24);

    /// <summary>The state file holds at most a few hundred short lines; anything bigger is not ours.</summary>
    private const long MaxFileBytes = 64 * 1024;

    /// <summary>Per kind. Keeps the state file far below <see cref="MaxFileBytes"/> (addresses have about 150 characters).</summary>
    private const int MaxUrls = 100;

    private static readonly Lazy<CatalogPace> _shared = new(() => new CatalogPace(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Dydus", "cache", "microsoft-catalog-quota.txt")));

    private readonly string? _path;
    private readonly Func<DateTime> _utcNow;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTime> _skippedUntil = new(StringComparer.Ordinal);

    /// <summary>Requests that stayed busy in one round, and when.</summary>
    private readonly Dictionary<string, DateTime> _busyAt = new(StringComparer.Ordinal);
    private DateTime _blockedUntil = DateTime.MinValue;

    /// <param name="path">State file, or null to keep the state in memory only.</param>
    /// <param name="utcNow">Clock, for tests.</param>
    public CatalogPace(string? path = null, Func<DateTime>? utcNow = null)
    {
        _path = path;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        Load();
    }

    /// <summary>
    /// The one of this process, kept in <c>%LOCALAPPDATA%\Dydus\cache</c>. WHY shared: the checks of the drivers and of
    /// the graphics card run side by side, and two copies would overwrite each other's file and not see each other's block.
    /// </summary>
    public static CatalogPace Shared => _shared.Value;

    /// <summary>How long nothing may be sent any more; zero when requests can go out. Never longer than <see cref="BlockDuration"/>.</summary>
    public TimeSpan BlockedFor
    {
        get
        {
            lock (_lock)
            {
                var now = _utcNow();
                Prune(now);
                return _blockedUntil > now ? _blockedUntil - now : TimeSpan.Zero;
            }
        }
    }

    /// <summary>
    /// How long to wait before asking again about devices the catalog was too busy for. WHY more than
    /// <see cref="BlockedFor"/>: without a block only some requests stay unanswered, and asking for them again at once
    /// would get the same busy pages.
    /// </summary>
    public TimeSpan RetryIn
    {
        get
        {
            lock (_lock)
            {
                var now = _utcNow();
                Prune(now);
                var until = _busyAt.Values.Select(at => at + BlockDuration).Append(_blockedUntil).Max();
                return until > now ? until - now : TimeSpan.Zero;
            }
        }
    }

    /// <summary>No server answers any more: send nothing for <see cref="BlockDuration"/>.</summary>
    public void Block()
    {
        lock (_lock)
        {
            var now = _utcNow();
            _blockedUntil = now + BlockDuration;
            Prune(now);
            Save();
        }
    }

    /// <summary>
    /// <paramref name="url"/> got only busy pages in one round of tries. WHY remembered: some requests get the busy page
    /// every time, whatever the load (IDs with braces do), and a check would wait for them again and again. Busy in a
    /// second round at least <see cref="BlockDuration"/> later, it is left out for <see cref="SkipDuration"/>.
    /// </summary>
    /// <returns>True when <paramref name="url"/> is left out from now on.</returns>
    public bool MarkBusy(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        lock (_lock)
        {
            var now = _utcNow();
            Prune(now);
            bool skip = false;
            if (!_busyAt.TryGetValue(url, out var before))
            {
                _busyAt[url] = now;
            }
            else if (now - before >= BlockDuration)
            {
                skip = true;
                _busyAt.Remove(url);
                _skippedUntil[url] = now + SkipDuration;
            }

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

    /// <summary>A real answer for <paramref name="url"/>: an earlier busy round no longer counts.</summary>
    public void MarkAnswered(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        lock (_lock)
        {
            if (_busyAt.Remove(url))
            {
                Save();
            }
        }
    }

    /// <summary>Whether <paramref name="url"/> is left out for now.</summary>
    public bool IsSkipped(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        lock (_lock)
        {
            Prune(_utcNow());
            return _skippedUntil.ContainsKey(url);
        }
    }

    private void Prune(DateTime now)
    {
        // WHY also entries from the future: a clock that was set back must not lock the catalog out until it catches up.
        if (_blockedUntil > now + BlockDuration)
        {
            _blockedUntil = DateTime.MinValue;
        }

        foreach (var (url, until) in _skippedUntil.ToList())
        {
            if (until <= now || until > now + SkipDuration)
            {
                _skippedUntil.Remove(url);
            }
        }

        foreach (var (url, at) in _busyAt.ToList())
        {
            if (now - at >= SkipDuration || at > now)
            {
                _busyAt.Remove(url);
            }
        }

        KeepNewest(_skippedUntil);
        KeepNewest(_busyAt);
    }

    private static void KeepNewest(Dictionary<string, DateTime> urls)
    {
        while (urls.Count > MaxUrls)
        {
            urls.Remove(urls.MinBy(e => e.Value).Key);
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
            foreach (string line in read ?? [])
            {
                // "<kind> <ticks>" or "<kind> <ticks> <url>"; catalog addresses are escaped and contain no spaces. Unknown
                // kinds are left out ("request" lines of versions up to 0.6, which counted requests).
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
                    case "blocked-until":
                        _blockedUntil = time;
                        break;
                    case "busy-url" when url is not null:
                        _busyAt[url] = time;
                        break;
                    case "skip-until" when url is not null:
                        _skippedUntil[url] = time;
                        break;
                }
            }

            Prune(_utcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Unreadable state: start without one. The catalog's busy page is still handled.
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

        static string Line(string kind, DateTime time, string? url = null) =>
            string.Create(CultureInfo.InvariantCulture, $"{kind} {time.Ticks}{(url is null ? "" : " " + url)}");

        try
        {
            string[] lines =
            [
                Line("blocked-until", _blockedUntil),
                .. _skippedUntil.Select(e => Line("skip-until", e.Value, e.Key)),
                .. _busyAt.Select(e => Line("busy-url", e.Value, e.Key)),
            ];
            string path = _path;
            UserProfile.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllLines(temp, lines);
                File.Move(temp, path, overwrite: true);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not saved: only the next run knows less.
        }
    }
}
