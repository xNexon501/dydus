namespace Dydus.Sources.Tests;

public class SourceExceptionTests
{
    [Fact]
    public void IsUnreachable_OnlyWhenNothingAnswered()
    {
        static bool Unreachable(Exception inner) => new SourceException("failed", inner).IsUnreachable;

        Assert.True(Unreachable(new HttpRequestException(HttpRequestError.NameResolutionError)));
        Assert.True(Unreachable(new HttpRequestException(HttpRequestError.ConnectionError)));
        Assert.False(Unreachable(new HttpRequestException(HttpRequestError.SecureConnectionError)));
        Assert.False(Unreachable(new OperationCanceledException()));
        Assert.False(new SourceException("failed").IsUnreachable);
    }
}
