using System.Net;
using System.Text;
using Dydus.Sources.AppUpdate;

namespace Dydus.Sources.Tests.AppUpdate;

/// <summary>
/// GitHub answers in <c>tests/fixtures/github/</c>: <c>latest-none.json</c> recorded 2026-12-05 for this repository
/// (no release yet, HTTP 404); <c>latest-v0.2.0.json</c> is a real "latest release" answer of another project recorded
/// the same day, with the repository, tag, author and asset changed to this project's.
/// </summary>
public class AppReleaseTests
{
    private static string Fixture(string name) => Fixtures.Oem("github", name);

    [Fact]
    public void LatestUri_IsTheProjectsLatestRelease() =>
        Assert.Equal("https://api.github.com/repos/xNexon501/dydus/releases/latest", GitHubRelease.LatestUri.AbsoluteUri);

    [Fact]
    public void Parse_Release()
    {
        var release = GitHubRelease.Parse(HttpStatusCode.OK, Fixture("latest-v0.2.0.json"));

        Assert.NotNull(release);
        Assert.Equal("0.2.0", release.Version.ToString());
        Assert.Equal("v0.2.0", release.Tag);
        Assert.Equal("https://github.com/xNexon501/dydus/releases/tag/v0.2.0", release.PageUrl.AbsoluteUri);
        Assert.Equal(new DateTimeOffset(2026, 9, 21, 18, 45, 34, TimeSpan.Zero), release.Published);
    }

    [Fact]
    public void Parse_NotFound_IsNoReleaseYet() =>
        Assert.Null(GitHubRelease.Parse(HttpStatusCode.NotFound, Fixture("latest-none.json")));

    [Theory]
    [InlineData("\"draft\": false", "\"draft\": true")]
    [InlineData("\"prerelease\": false", "\"prerelease\": true")]
    [InlineData("\"tag_name\": \"v0.2.0\"", "\"tag_name\": \"v0.2.0-beta.1\"")]
    public void Parse_DraftOrPrerelease_IsNotOffered(string from, string to) =>
        Assert.Null(GitHubRelease.Parse(HttpStatusCode.OK, Fixture("latest-v0.2.0.json").Replace(from, to, StringComparison.Ordinal)));

    [Theory]
    [InlineData("https://github.com/someone-else/dydus/releases/tag/v0.2.0")]
    [InlineData("https://github.com/xNexon501/dydus-fake/releases/tag/v0.2.0")]
    [InlineData("http://github.com/xNexon501/dydus/releases/tag/v0.2.0")]
    [InlineData("https://example.com/xNexon501/dydus/releases/tag/v0.2.0")]
    public void Parse_PageOutsideTheProjectsReleases_Throws(string page)
    {
        string json = Fixture("latest-v0.2.0.json")
            .Replace("\"html_url\": \"https://github.com/xNexon501/dydus/releases/tag/v0.2.0\"", $"\"html_url\": \"{page}\"", StringComparison.Ordinal);

        Assert.Throws<SourceException>(() => GitHubRelease.Parse(HttpStatusCode.OK, json));
    }

    [Theory]
    [InlineData("\"tag_name\": \"v0.2.0\"", "\"tag_name\": \"latest\"")]
    [InlineData("\"tag_name\": \"v0.2.0\"", "\"tag_name\": 2")]
    [InlineData("\"html_url\": \"https://github.com/xNexon501/dydus/releases/tag/v0.2.0\",", "")]
    public void Parse_UnexpectedFormat_Throws(string from, string to) =>
        Assert.Throws<SourceException>(() => GitHubRelease.Parse(HttpStatusCode.OK, Fixture("latest-v0.2.0.json").Replace(from, to, StringComparison.Ordinal)));

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    public void Parse_NotAnObject_Throws(string json) =>
        Assert.Throws<SourceException>(() => GitHubRelease.Parse(HttpStatusCode.OK, json));

    [Fact]
    public async Task Source_AsksTheLatestReleaseOnce_AndParsesIt()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(Fixture("latest-v0.2.0.json"), Encoding.UTF8, "application/json"),
        });
        using var source = new AppReleaseSource(handler);

        var release = await source.GetLatestAsync(TestContext.Current.CancellationToken);

        Assert.Equal("0.2.0", release?.Version.ToString());
        Assert.Equal([GitHubRelease.LatestUri], handler.Requests);
    }

    [Fact]
    public async Task Source_NotFound_IsNull()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(Fixture("latest-none.json"), Encoding.UTF8, "application/json"),
        });
        using var source = new AppReleaseSource(handler);

        Assert.Null(await source.GetLatestAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Source_RateLimited_Throws()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var source = new AppReleaseSource(handler);

        await Assert.ThrowsAsync<SourceException>(() => source.GetLatestAsync(TestContext.Current.CancellationToken));
    }
}
