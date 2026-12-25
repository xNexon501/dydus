using System.Net;
using Dydus.Sources.Gpu;

namespace Dydus.Sources.Tests.Gpu;

public class VendorHttpClientTests
{
    private static readonly Uri _uri = new("https://example.test/list");
    private static readonly IReadOnlySet<string> _hosts = new HashSet<string>(["example.test"]);

    private static VendorHttpClient Client(HttpMessageHandler handler, int milliseconds) =>
        new("Maker", _hosts, 1024, handler, silence: [TimeSpan.FromMilliseconds(milliseconds), TimeSpan.FromMilliseconds(milliseconds)]);

    private sealed class Handler(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(++Calls, cancellationToken);
    }

    /// <summary>Gives one byte at a time, with a pause before each.</summary>
    private sealed class SlowStream(int bytes, TimeSpan pause) : Stream
    {
        private int _left = bytes;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(pause, cancellationToken);
            if (_left == 0)
            {
                return 0;
            }

            _left--;
            buffer.Span[0] = (byte)'x';
            return 1;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task SilentServer_IsTriedTwiceAndThenNoAnswer()
    {
        using var handler = new Handler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage();
        });
        using var client = Client(handler, 50);

        var error = await Assert.ThrowsAsync<SourceException>(() => client.GetAsync(_uri, s => s, TestContext.Current.CancellationToken));

        Assert.Equal(SourceProblem.NoAnswer, SourceProblems.Of(error));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task SlowAnswer_IsNotSilence()
    {
        // Longer than the silence allowed, but never silent for that long.
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(8, TimeSpan.FromMilliseconds(100))) }));
        using var client = Client(handler, 600);

        Assert.Equal("xxxxxxxx", await client.GetAsync(_uri, s => s, TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task AnswerThatStopsInTheMiddle_IsNoAnswer()
    {
        using var handler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(8, Timeout.InfiniteTimeSpan)) }));
        using var client = Client(handler, 50);

        await Assert.ThrowsAsync<SourceException>(() => client.GetAsync(_uri, s => s, TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task UsersCancel_IsNotTriedAgain()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new Handler(async (_, ct) =>
        {
            await cancel.CancelAsync();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage();
        });
        using var client = Client(handler, 5000);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAsync(_uri, s => s, cancel.Token));
        Assert.Equal(1, handler.Calls);
    }
}
