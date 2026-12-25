using System.Collections.Concurrent;
using Dydus.Core.Drivers;

namespace Dydus.Engine;

/// <summary>
/// The files one run downloads, each only once and only so many at the same time. WHY once: a maker puts the drivers of
/// many devices into one file, and every device downloaded it again (in a real run 305 of 569 MB were such copies).
/// </summary>
internal sealed class RunFiles(int maxParallel) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(maxParallel);
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _byHash = new(StringComparer.Ordinal);

    /// <summary>
    /// The path of the file, from <paramref name="fetch"/> or from another item of the run that has or gets the same one
    /// (<c>Shared</c>). WHY by SHA-256: the downloader has checked it, so an equal hash is the same file. Intel's list has only a SHA-1:
    /// there the address has to be the same too. Without either nothing is shared. When the other item's download fails, this one downloads the file itself.
    /// </summary>
    /// <param name="joined">Called when another item is downloading the file and this one waits for it.</param>
    public async Task<(string Path, bool Shared)> GetAsync(PackageDownload download, Func<Task<string>> fetch, Action? joined, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(download);
        ArgumentNullException.ThrowIfNull(fetch);
        string? key = download.Sha256 is { } hash ? Convert.ToHexString(hash)
            : download.Sha1 is { } sha1 ? $"{download.Url.AbsoluteUri} {Convert.ToHexString(sha1)}"
            : null;
        if (key is null)
        {
            return (await InSlotAsync(fetch, ct).ConfigureAwait(false), false);
        }

        var own = new Lazy<Task<string>>(() => InSlotAsync(fetch, ct));
        while (true)
        {
            var used = _byHash.GetOrAdd(key, own);
            if (used != own && !used.Value.IsCompleted)
            {
                joined?.Invoke();
            }

            try
            {
                return (await used.Value.ConfigureAwait(false), used != own);
            }
            catch (Exception ex)
            {
                _byHash.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(key, used));
                if (used == own || ex is OperationCanceledException)
                {
                    throw;
                }
            }
        }
    }

    public void Dispose() => _slots.Dispose();

    /// <summary>WHY only around the download itself: an item that waits for another one's file must not hold a slot.</summary>
    private async Task<string> InSlotAsync(Func<Task<string>> fetch, CancellationToken ct)
    {
        await _slots.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await fetch().ConfigureAwait(false);
        }
        finally
        {
            _slots.Release();
        }
    }
}
