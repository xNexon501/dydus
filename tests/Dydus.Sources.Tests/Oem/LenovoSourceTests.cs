using System.Net;
using System.Security.Cryptography;
using Dydus.Core.Inf;
using Dydus.Sources.Oem;

namespace Dydus.Sources.Tests.Oem;

public sealed class LenovoSourceTests : IDisposable
{
    private const string Audio = "n32a134w_2_.xml";
    private const string SerialIo = "n32li04w_2_.xml";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26200);
    private static readonly string[] _devices = [@"PCI\VEN_8086&DEV_A0E8", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0287&SUBSYS_17AA22C0"];

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task ASecondCheck_AsksForTheCatalogOnly()
    {
        var (first, asked) = await LoadAsync();
        Assert.Equal(3, asked.Count);

        var (second, askedAgain) = await LoadAsync();

        Assert.Equal("/catalog/20XW_Win11.xml", Assert.Single(askedAgain).AbsolutePath);
        Assert.NotEmpty(first.Candidates);
        Assert.Equal(first.Candidates.Select(c => (c.Id, c.Version)), second.Candidates.Select(c => (c.Id, c.Version)));
        Assert.Equal(0, second.SkippedDescriptors);
    }

    /// <summary>The folder can be written by anything that runs as the user.</summary>
    [Fact]
    public async Task AKeptDescriptorThatWasChanged_IsFetchedAgain()
    {
        await LoadAsync();
        foreach (string file in Directory.GetFiles(_dir))
        {
            File.WriteAllText(file, "<Package id=\"evil\"/>");
        }

        var (load, asked) = await LoadAsync();

        Assert.Equal(3, asked.Count);
        Assert.Equal(0, load.SkippedDescriptors);
        Assert.NotEmpty(load.Candidates);
    }

    [Fact]
    public async Task ADescriptorThatDoesNotMatchTheCatalog_IsNotKept()
    {
        var (load, _) = await LoadAsync(served: name => name == Audio ? "<Package/>"u8.ToArray() : Fixtures.OemBytes("lenovo", name));
        Assert.Equal(1, load.SkippedDescriptors);

        var (_, asked) = await LoadAsync();

        Assert.Contains(asked, u => u.AbsolutePath.EndsWith(Audio, StringComparison.Ordinal));
        Assert.DoesNotContain(asked, u => u.AbsolutePath.EndsWith(SerialIo, StringComparison.Ordinal));
    }

    private async Task<(LenovoLoad Load, List<Uri> Asked)> LoadAsync(Func<string, byte[]>? served = null)
    {
        served ??= name => Fixtures.OemBytes("lenovo", name);
        string catalog = $"<packages>{Entry(Audio)}{Entry(SerialIo)}</packages>";
        using var handler = new FakeHandler(uri => uri.AbsolutePath.StartsWith("/catalog/", StringComparison.Ordinal)
            ? FakeHandler.Html(catalog)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(served(uri.Segments[^1])) });
        var load = await LenovoSource.LoadAsync(
            "20XW", _win11, "N32ET75W (1.51 )", _devices, new ResponseCache(_dir, LenovoSource.DescriptorTtl), log: null, TestContext.Current.CancellationToken, handler);
        return (load!, handler.Requests);
    }

    private static string Entry(string name) => $"""
        <package>
          <location>https://download.lenovo.com/pccbbs/mobiles/{name}</location>
          <category>Audio</category>
          <checksum type="SHA256">{Convert.ToHexString(SHA256.HashData(Fixtures.OemBytes("lenovo", name)))}</checksum>
        </package>
        """;
}
