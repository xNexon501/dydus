namespace Dydus.Engine;

/// <param name="Items">One task per item, in item order: the download's result, or its exception.</param>
/// <param name="Completion">Done when every lookup and download has finished, whatever the outcome. Never faults.</param>
public sealed record DownloadRun<TResult>(IReadOnlyList<Task<TResult>> Items, Task Completion);

/// <summary>
/// Runs a lookup for each item one at a time, in item order, and the downloads that follow in parallel, at most
/// <c>maxParallel</c> at once. WHY lookups one at a time: a lookup ahead of a free download slot gains nothing; the
/// file downloads go to a CDN and can run side by side.
/// </summary>
public static class ParallelDownloads
{
    /// <summary>
    /// Starts the run in the background and returns at once. A failed lookup or download faults only that item's
    /// task; the run goes on with the next. Once <paramref name="cancellationToken"/> is cancelled, every item that
    /// has not finished ends as cancelled.
    /// </summary>
    public static DownloadRun<TResult> Start<TItem, TLookup, TResult>(
        IReadOnlyList<TItem> items,
        int maxParallel,
        Func<TItem, int, CancellationToken, Task<TLookup>> lookup,
        Func<TItem, int, TLookup, CancellationToken, Task<TResult>> download,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxParallel, 1);
        ArgumentNullException.ThrowIfNull(lookup);
        ArgumentNullException.ThrowIfNull(download);

        // WHY RunContinuationsAsynchronously: the consumer's code after an await must not run inside the producer
        // loop (it installs drivers, which takes minutes and would hold up the next lookup).
        var results = items.Select(_ => new TaskCompletionSource<TResult>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var completion = Task.Run(() => ProduceAsync(items, maxParallel, lookup, download, results, cancellationToken), CancellationToken.None);
        return new DownloadRun<TResult>([.. results.Select(r => r.Task)], completion);
    }

    private static async Task ProduceAsync<TItem, TLookup, TResult>(
        IReadOnlyList<TItem> items,
        int maxParallel,
        Func<TItem, int, CancellationToken, Task<TLookup>> lookup,
        Func<TItem, int, TLookup, CancellationToken, Task<TResult>> download,
        TaskCompletionSource<TResult>[] results,
        CancellationToken ct)
    {
        using var gate = new SemaphoreSlim(maxParallel);
        var running = new List<Task>();
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    results[i].TrySetCanceled(ct);
                    continue;
                }

                try
                {
                    // WHY the slot before the lookup: a run stopped while it waits for a slot must not have asked for nothing.
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    SetFailed(results[i], ex, ct);
                    continue;
                }

                TLookup found;
                try
                {
                    found = await lookup(items[i], i, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    gate.Release();
                    SetFailed(results[i], ex, ct);
                    continue;
                }

                int index = i;
                running.Add(Task.Run(
                    async () =>
                    {
                        try
                        {
                            results[index].TrySetResult(await download(items[index], index, found, ct).ConfigureAwait(false));
                        }
                        catch (Exception ex)
                        {
                            SetFailed(results[index], ex, ct);
                        }
                        finally
                        {
                            gate.Release();
                        }
                    },
                    CancellationToken.None));
            }
        }
        finally
        {
            // WHY wait here: the gate must outlive the downloads that release it, and Completion promises that
            // nothing is still writing files when it is done.
            await Task.WhenAll(running).ConfigureAwait(false);
        }
    }

    private static void SetFailed<TResult>(TaskCompletionSource<TResult> result, Exception ex, CancellationToken ct)
    {
        if (ex is OperationCanceledException && ct.IsCancellationRequested)
        {
            result.TrySetCanceled(ct);
        }
        else
        {
            result.TrySetException(ex);
        }
    }
}
