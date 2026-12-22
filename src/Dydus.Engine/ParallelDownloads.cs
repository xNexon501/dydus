namespace Dydus.Engine;

/// <param name="Items">One task per item, in item order: the download's result, or its exception.</param>
/// <param name="Completion">Done when every lookup and download has finished, whatever the outcome. Never faults.</param>
public sealed record DownloadRun<TResult>(IReadOnlyList<Task<TResult>> Items, Task Completion);

/// <summary>
/// Gets every item's file side by side. WHY no limit here: what has to be limited limits itself, the catalog requests in
/// the catalog source and the file downloads in <see cref="RunFiles"/>. A limit on whole items let one that only waited
/// (for the catalog, or for another item's download of the same file) keep a ready one from starting.
/// </summary>
public static class ParallelDownloads
{
    /// <summary>
    /// Starts all items in the background and returns at once. A failure faults only that item's task. Once
    /// <paramref name="cancellationToken"/> is cancelled, every item that has not finished ends as cancelled.
    /// </summary>
    public static DownloadRun<TResult> Start<TItem, TResult>(
        IReadOnlyList<TItem> items,
        Func<TItem, int, CancellationToken, Task<TResult>> get,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(get);
        Task<TResult>[] tasks = [.. items.Select((item, index) => Task.Run(() => OneAsync(item, index), CancellationToken.None))];
        return new DownloadRun<TResult>(tasks, AllDoneAsync());

        async Task AllDoneAsync() => await ((Task)Task.WhenAll(tasks)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        async Task<TResult> OneAsync(TItem item, int index)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await get(item, index, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // WHY another exception: a timeout inside a request looks like a cancel, and nobody cancelled.
                throw new TimeoutException("the download timed out", ex);
            }
        }
    }
}
