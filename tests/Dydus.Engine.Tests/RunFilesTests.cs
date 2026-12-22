using Dydus.Core.Drivers;

namespace Dydus.Engine.Tests;

public class RunFilesTests
{
    private static PackageDownload File(byte hash, bool known = true) =>
        new(new Uri("https://catalog.s.download.windowsupdate.com/a.cab"), "a.cab", known ? [.. Enumerable.Repeat(hash, 32)] : null, null);

    [Fact]
    public async Task SameFile_IsFetchedOnce()
    {
        var files = new RunFiles();
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int fetches = 0;

        // The second item asks while the first one's download still runs.
        var first = files.GetAsync(File(1), () =>
        {
            fetches++;
            return started.Task;
        });
        var second = files.GetAsync(File(1), () => throw new InvalidOperationException("fetched again"));
        var other = await files.GetAsync(File(2), () => Task.FromResult("2.cab"));
        started.SetResult("1.cab");

        Assert.Equal(("1.cab", false), await first);
        Assert.Equal(("1.cab", true), await second);
        Assert.Equal(("2.cab", false), other);
        Assert.Equal(1, fetches);
    }

    [Fact]
    public async Task FailedDownload_IsTriedByTheNextItemItself()
    {
        var files = new RunFiles();
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = files.GetAsync(File(1), () => started.Task);
        var second = files.GetAsync(File(1), () => Task.FromResult("own.cab"));

        started.SetException(new IOException("lost"));

        await Assert.ThrowsAsync<IOException>(() => first);
        Assert.Equal(("own.cab", false), await second);
    }

    [Fact]
    public async Task WithoutAHash_NothingIsShared()
    {
        var files = new RunFiles();
        await files.GetAsync(File(1, known: false), () => Task.FromResult("1.cab"));

        Assert.Equal(("2.cab", false), await files.GetAsync(File(1, known: false), () => Task.FromResult("2.cab")));
    }
}
