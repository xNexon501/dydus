using Dydus.Core.Drivers;
using Dydus.Core.Inf;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class CatalogDownloadTests
{
    private const string DalUrl =
        "https://catalog.s.download.windowsupdate.com/d/msdownload/update/driver/drvs/2026/03/556e5756-f021-4eeb-9ef8-8e923bcf5f95_85675e08cf00850cf3e09641fa3a3d7f5b1c7aa8.cab";

    private static readonly Guid _dalId = Guid.Parse(Fixtures.DalUpdateId);

    [Fact]
    public void ParseDownloadDialog_RecordedDalPage()
    {
        var file = Assert.Single(CatalogParser.ParseDownloadDialog(Fixtures.DownloadDialogDal, _dalId));

        Assert.Equal(new Uri(DalUrl), file.Url);
        Assert.Equal("556e5756-f021-4eeb-9ef8-8e923bcf5f95_85675e08cf00850cf3e09641fa3a3d7f5b1c7aa8.cab", file.FileName);
        // The hashes the downloaded CAB actually had (checked with sha1sum/sha256sum on 2026-11-29).
        Assert.Equal("5d6277f3a8dc2f57700ebbd12b55a44d197004a44b7b6672cdee755193d7891b", Convert.ToHexStringLower(file.Sha256!));
        Assert.Equal("85675e08cf00850cf3e09641fa3a3d7f5b1c7aa8", Convert.ToHexStringLower(file.Sha1!));
    }

    [Fact]
    public void ParseDownloadDialog_OtherUpdateId_Throws() =>
        Assert.Throws<SourceException>(() => CatalogParser.ParseDownloadDialog(Fixtures.DownloadDialogDal, Guid.NewGuid()));

    [Theory]
    [InlineData("https://catalog.s.download.windowsupdate.com/", "https://evil.example.com/")]
    [InlineData("https://catalog.s.download.windowsupdate.com/", "http://catalog.s.download.windowsupdate.com/")]
    [InlineData("https://catalog.s.download.windowsupdate.com/", "https://catalog.s.download.windowsupdate.com:8443/")]
    [InlineData("https://catalog.s.download.windowsupdate.com/", "https://user@catalog.s.download.windowsupdate.com/")]
    [InlineData("files[0].fileName = '556e5756", "files[0].fileName = 'other")]
    [InlineData("files[0].fileName = '556e5756", "files[0].fileName = '..\\556e5756")]
    [InlineData("files[0].sha256 = 'XWJ386jcL1dwDrvRK1WkTRlwBKRLe2Zyze51UZPXiRs='", "files[0].sha256 = ''")]
    [InlineData("files[0].sha256 = 'XWJ386jcL1dwDrvRK1WkTRlwBKRLe2Zyze51UZPXiRs='", "files[0].sha256 = 'hWdeCM8AhQzz4JZB+jo9f1sceqg='")]
    [InlineData("files[0].digest = 'hWdeCM8AhQzz4JZB+jo9f1sceqg='", "files[0].digest = 'not base64!'")]
    [InlineData("downloadInformation[0].files[0].url", "downloadInformation[1].files[0].url")]
    [InlineData("downloadInformation[0].updateID", "downloadInformation[1].updateID")]
    public void ParseDownloadDialog_TamperedPage_Throws(string original, string replacement)
    {
        string html = Fixtures.DownloadDialogDal;
        Assert.Contains(original, html, StringComparison.Ordinal);

        Assert.Throws<SourceException>(() => CatalogParser.ParseDownloadDialog(html.Replace(original, replacement, StringComparison.Ordinal), _dalId));
    }

    [Fact]
    public void ParseDownloadDialog_WithoutSha1_StillReadsSha256()
    {
        string html = Fixtures.DownloadDialogDal.Replace("files[0].digest = 'hWdeCM8AhQzz4JZB+jo9f1sceqg='", "files[0].digest = ''", StringComparison.Ordinal);

        var file = Assert.Single(CatalogParser.ParseDownloadDialog(html, _dalId));
        Assert.Null(file.Sha1);
        Assert.Equal(32, file.Sha256!.Length);
    }

    [Fact]
    public void ParseDownloadDialog_NoFiles_Throws()
    {
        string html = string.Join('\n', Fixtures.DownloadDialogDal.Split('\n').Where(l => !l.Contains(".files[0].", StringComparison.Ordinal)));

        Assert.Throws<SourceException>(() => CatalogParser.ParseDownloadDialog(html, _dalId));
    }

    [Fact]
    public async Task GetDownloadAsync_ServiceDown_PostsTheUpdateIdAndIsNeverCached()
    {
        var handler = new FakeHandler(_ => FakeHandler.Html(Fixtures.DownloadDialogDal));
        string dir = Path.Combine(Path.GetTempPath(), "dydus-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ResponseCache(dir, TimeSpan.FromHours(1));
            using var service = new FakeSyncService { Down = System.Net.HttpStatusCode.ServiceUnavailable };
            using var source = new MicrosoftUpdateCatalogSource(new CatalogClient(() => handler, cache, TimeSpan.Zero), new SyncServiceClient(service), cache);

            var first = await source.GetDownloadAsync(_dalId, TestContext.Current.CancellationToken);
            var second = await source.GetDownloadAsync(_dalId, TestContext.Current.CancellationToken);

            Assert.Equal(new Uri(DalUrl), first.Url);
            Assert.Equal(first.Url, second.Url);
            Assert.Equal(2, handler.Sent.Count);
            Assert.All(handler.Sent, s => Assert.Equal(HttpMethod.Post, s.Method));
            Assert.Equal(
                "updateIDs=" + Uri.EscapeDataString($$"""[{"size":0,"languages":"","uidInfo":"{{Fixtures.DalUpdateId}}","updateID":"{{Fixtures.DalUpdateId}}"}]"""),
                handler.Sent[0].Body?.Replace("+", "%20", StringComparison.Ordinal));
            Assert.Equal(new Uri("https://www.catalog.update.microsoft.com/DownloadDialog.aspx"), handler.Requests[0]);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }
}
