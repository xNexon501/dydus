namespace Dydus.Engine.Tests;

public class ParallelDownloadsTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnItemThatWaits_KeepsNoOtherFromFinishing()
    {
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = ParallelDownloads.Start([0, 1, 2, 3, 4, 5, 6, 7], (item, _, _) => item < 7 ? release.Task : Task.FromResult(item), Ct);

        Assert.Equal(7, await run.Items[7].WaitAsync(_timeout, Ct));
        Assert.False(run.Completion.IsCompleted);
        release.SetResult(1);
        await run.Completion.WaitAsync(_timeout, Ct);
        int[] results = await Task.WhenAll(run.Items);
        Assert.Equal([1, 1, 1, 1, 1, 1, 1, 7], results);
    }

    [Fact]
    public async Task FailureFaultsOnlyThatItem()
    {
        var run = ParallelDownloads.Start([0, 1], (item, index, _) => index == 0 ? Task.FromException<int>(new IOException("lookup failed")) : Task.FromResult(item), Ct);

        await run.Completion.WaitAsync(_timeout, Ct);
        Assert.Equal("lookup failed", (await Assert.ThrowsAsync<IOException>(() => run.Items[0])).Message);
        Assert.Equal(1, await run.Items[1]);
    }

    [Fact]
    public async Task ATimeoutIsAFailure_NotACancel()
    {
        var run = ParallelDownloads.Start([0], (_, _, _) => Task.FromException<int>(new TaskCanceledException()), Ct);

        Assert.Equal("the download timed out", (await Assert.ThrowsAsync<TimeoutException>(() => run.Items[0])).Message);
    }

    [Fact]
    public async Task CancelEndsUnfinishedItemsAsCancelled()
    {
        using var cancel = new CancellationTokenSource();
        var run = ParallelDownloads.Start(
            [0, 1, 2, 3],
            async (item, _, ct) =>
            {
                await Task.Delay(item == 0 ? 0 : Timeout.Infinite, ct);
                return item;
            },
            cancel.Token);

        Assert.Equal(0, await run.Items[0].WaitAsync(_timeout, Ct));
        await cancel.CancelAsync();
        await run.Completion.WaitAsync(_timeout, Ct);
        Assert.All(run.Items.Skip(1), item => Assert.True(item.IsCanceled));
    }
}
