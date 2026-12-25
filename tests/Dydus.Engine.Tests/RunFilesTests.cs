using Dydus.Core.Drivers;

namespace Dydus.Engine.Tests;

public class RunFilesTests
{
    private static PackageDownload File(byte hash, bool known = true) =>
        new(new Uri("https://catalog.s.download.windowsupdate.com/a.cab"), "a.cab", known ? [.. Enumerable.Repeat(hash, 32)] : null, null);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SameFile_IsFetchedOnce()
    {
        using var files = new RunFiles(3);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int fetches = 0;

        // The second item asks while the first one's download still runs.
        var first = files.GetAsync(File(1), () =>
        {
            fetches++;
            return started.Task;
        }, null, Ct);
        int joined = 0;
        var second = files.GetAsync(File(1), () => throw new InvalidOperationException("fetched again"), () => joined++, Ct);
        var other = await files.GetAsync(File(2), () => Task.FromResult("2.cab"), null, Ct);
        started.SetResult("1.cab");

        Assert.Equal(("1.cab", false), await first);
        Assert.Equal(("1.cab", true), await second);
        Assert.Equal(("2.cab", false), other);
        Assert.Equal(1, fetches);
        Assert.Equal(1, joined);

        // The file is there by now, so there is nothing to wait for.
        Assert.Equal(("1.cab", true), await files.GetAsync(File(1), () => throw new InvalidOperationException("fetched again"), () => joined++, Ct));
        Assert.Equal(1, joined);
    }

    [Fact]
    public async Task FailedDownload_IsTriedByTheNextItemItself()
    {
        using var files = new RunFiles(3);
        var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = files.GetAsync(File(1), () => started.Task, null, Ct);
        var second = files.GetAsync(File(1), () => Task.FromResult("own.cab"), null, Ct);

        started.SetException(new IOException("lost"));

        await Assert.ThrowsAsync<IOException>(() => first);
        Assert.Equal(("own.cab", false), await second);
    }

    /// <summary>Intel's list has only a SHA-1: two cards with one graphics package of 900 MB.</summary>
    [Fact]
    public async Task WithASha1_TheSameAddressIsSharedToo()
    {
        static PackageDownload Listed(string name) => new(new Uri($"https://downloadmirror.intel.com/1/{name}"), name, null, [.. Enumerable.Repeat((byte)1, 20)]) { SignerOnly = true };
        using var files = new RunFiles(3);
        await files.GetAsync(Listed("a.exe"), () => Task.FromResult("1.exe"), null, Ct);

        Assert.Equal(("1.exe", true), await files.GetAsync(Listed("a.exe"), () => throw new InvalidOperationException("fetched again"), null, Ct));
        Assert.Equal(("2.exe", false), await files.GetAsync(Listed("b.exe"), () => Task.FromResult("2.exe"), null, Ct));
    }

    [Fact]
    public async Task WithoutAHash_NothingIsShared()
    {
        using var files = new RunFiles(3);
        await files.GetAsync(File(1, known: false), () => Task.FromResult("1.cab"), null, Ct);

        Assert.Equal(("2.cab", false), await files.GetAsync(File(1, known: false), () => Task.FromResult("2.cab"), null, Ct));
    }

    /// <summary>An item that waits for another one's download of the same file must not keep a third one from starting.</summary>
    [Fact]
    public async Task OnlySoManyDownloadsAtOnce_AndOneThatOnlyWaitsTakesNoSlot()
    {
        using var files = new RunFiles(2);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0;
        Task<string> Fetch()
        {
            running++;
            return release.Task;
        }

        var first = files.GetAsync(File(1), Fetch, null, Ct);
        var same = files.GetAsync(File(1), Fetch, null, Ct);
        var second = files.GetAsync(File(2), Fetch, null, Ct);
        var third = files.GetAsync(File(3), Fetch, null, Ct);

        Assert.Equal(2, running);
        release.SetResult("x.cab");
        await Task.WhenAll(first, same, second, third);
        Assert.Equal(3, running);
    }
}
