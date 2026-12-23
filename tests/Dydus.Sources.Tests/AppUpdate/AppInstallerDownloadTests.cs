using System.Net;
using Dydus.Core.Background;
using Dydus.Sources.AppUpdate;

namespace Dydus.Sources.Tests.AppUpdate;

/// <summary>
/// <c>latest-v0.2.0-installer.json</c> is <c>latest-v0.2.0.json</c> with the assets a DYDUŚ release has (installer,
/// portable exe, SBOM, <c>SHA256SUMS</c>); sizes and digests are those of the release build of 2026-12-09.
/// </summary>
public class AppInstallerDownloadTests
{
    private const string SetupUrl = "https://github.com/xNexon501/dydus/releases/download/v0.2.0/Dydus-0.2.0-setup.exe";
    private const string SetupDigest = "d819c3a4392a5b5e6eb272d4c1da9ed1f85538a97a26b32619b3203b0af3f37e";

    private static readonly AppVersion _running = AppVersion.Parse("0.1.0")!;

    private static string Fixture => Fixtures.Oem("github", "latest-v0.2.0-installer.json");

    private static AppRelease Parse(string json) => GitHubRelease.Parse(HttpStatusCode.OK, json)!;

    [Theory]
    [InlineData("Dydus-0.8.2-setup.exe", "0.8.2")]
    [InlineData("Dydus-0.8.2-portable.exe", null)]
    [InlineData("Dydus--setup.exe", null)]
    [InlineData("Dydus-setup.exe", null)]
    [InlineData("", null)]
    public void VersionOf_ReadsTheInstallersName(string name, string? expected) =>
        Assert.Equal(expected, AppInstallerDownload.VersionOf(name)?.ToString());

    [Fact]
    public void Parse_ReadsTheAssets()
    {
        var release = Parse(Fixture);

        Assert.Equal(["Dydus-0.2.0-portable.exe", "Dydus-0.2.0-sbom.spdx.json", "Dydus-0.2.0-setup.exe", "SHA256SUMS"], release.Assets.Select(a => a.Name));
        var setup = release.Assets[2];
        Assert.Equal(SetupUrl, setup.Url.AbsoluteUri);
        Assert.Equal(81805987, setup.Size);
        Assert.Equal(SetupDigest, Convert.ToHexStringLower(setup.Sha256!));
    }

    [Theory]
    [InlineData("https://github.com/someone-else/dydus/releases/download/v0.2.0/Dydus-0.2.0-setup.exe")]
    [InlineData("https://github.com/xNexon501/dydus/releases/download/v0.1.0/Dydus-0.2.0-setup.exe")]
    [InlineData("https://github.com/xNexon501/dydus/releases/download/v0.2.0/Other.exe")]
    [InlineData("http://github.com/xNexon501/dydus/releases/download/v0.2.0/Dydus-0.2.0-setup.exe")]
    [InlineData("https://example.com/xNexon501/dydus/releases/download/v0.2.0/Dydus-0.2.0-setup.exe")]
    public void Parse_AssetOutsideTheReleasesFolder_IsSkipped_NotTheRelease(string url)
    {
        var release = Parse(Fixture.Replace($"\"browser_download_url\": \"{SetupUrl}\"", $"\"browser_download_url\": \"{url}\"", StringComparison.Ordinal));

        Assert.Equal("0.2.0", release.Version.ToString());
        Assert.DoesNotContain(release.Assets, a => a.Name == "Dydus-0.2.0-setup.exe");
    }

    [Fact]
    public void Parse_AssetNotUploaded_IsSkipped()
    {
        // The setup asset's own "state" (the first one after its name): GitHub's state of an upload not finished.
        string json = Fixture;
        int setup = json.IndexOf("\"name\": \"Dydus-0.2.0-setup.exe\"", StringComparison.Ordinal);
        int state = json.IndexOf("\"state\": \"uploaded\"", setup, StringComparison.Ordinal);
        json = json[..state] + "\"state\": \"starter\"" + json[(state + "\"state\": \"uploaded\"".Length)..];

        Assert.DoesNotContain(Parse(json).Assets, a => a.Name == "Dydus-0.2.0-setup.exe");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"sha1:0123\"")]
    [InlineData("\"sha256:d819\"")]
    [InlineData("\"sha256:zz19c3a4392a5b5e6eb272d4c1da9ed1f85538a97a26b32619b3203b0af3f37e\"")]
    public void Parse_UnusableDigest_IsNoHash(string digest)
    {
        var release = Parse(Fixture.Replace($"\"digest\": \"sha256:{SetupDigest}\"", $"\"digest\": {digest}", StringComparison.Ordinal));

        Assert.Null(release.Assets.Single(a => a.Name == "Dydus-0.2.0-setup.exe").Sha256);
    }

    [Fact]
    public void For_PicksTheInstaller_WithItsHash()
    {
        var download = AppInstallerDownload.For(Parse(Fixture), _running);

        Assert.Equal(SetupUrl, download.Url.AbsoluteUri);
        Assert.Equal("Dydus-0.2.0-setup.exe", download.FileName);
        Assert.Equal(SetupDigest, Convert.ToHexStringLower(download.Sha256!));
        Assert.False(download.SignerOnly);
    }

    [Fact]
    public void For_NoInstaller_Throws() =>
        Assert.Throws<SourceException>(() => AppInstallerDownload.For(Parse(Fixtures.Oem("github", "latest-v0.2.0.json")), _running));

    [Fact]
    public void For_NoHash_Throws() =>
        Assert.Throws<SourceException>(() => AppInstallerDownload.For(
            Parse(Fixture.Replace($"\"digest\": \"sha256:{SetupDigest}\"", "\"digest\": null", StringComparison.Ordinal)), _running));

    [Fact]
    public void For_TooLarge_Throws() =>
        Assert.Throws<SourceException>(() => AppInstallerDownload.For(
            Parse(Fixture.Replace("\"size\": 81805987", $"\"size\": {AppInstallerDownload.MaxBytes + 1}", StringComparison.Ordinal)), _running));

    [Theory]
    [InlineData("0.2.0")]
    [InlineData("0.2.0-beta.1")]
    [InlineData("0.1.9")]
    public void For_SameOrNewerThanTheRunningApp(string running) =>
        Assert.NotNull(AppInstallerDownload.For(Parse(Fixture), AppVersion.Parse(running)!));

    [Theory]
    [InlineData("0.2.0-beta.1")]
    [InlineData("0.1.9")]
    public void For_Update_NewerThanTheRunningApp(string running) =>
        Assert.NotNull(AppInstallerDownload.For(Parse(Fixture), AppVersion.Parse(running)!, update: true));

    [Theory]
    [InlineData("0.2.0")]
    [InlineData("0.2.1")]
    [InlineData("1.0.0")]
    public void For_Update_SameOrOlder_Throws(string running) =>
        Assert.Throws<SourceException>(() => AppInstallerDownload.For(Parse(Fixture), AppVersion.Parse(running)!, update: true));

    [Theory]
    [InlineData("0.2.1")]
    [InlineData("0.3.0-beta.1")]
    [InlineData("1.0.0")]
    public void For_OlderThanTheRunningApp_Throws(string running) =>
        Assert.Throws<SourceException>(() => AppInstallerDownload.For(Parse(Fixture), AppVersion.Parse(running)!));

    [Theory]
    [InlineData("\"name\": \"Dydus-0.2.0-setup.exe\"", "\"name\": 5")]
    [InlineData("\"size\": 81805987", "\"size\": \"81805987\"")]
    [InlineData("\"state\": \"uploaded\"", "\"state\": 1")]
    [InlineData("\"browser_download_url\": \"https://github.com/xNexon501/dydus/releases/download/v0.2.0/Dydus-0.2.0-setup.exe\"", "\"browser_download_url\": []")]
    public void Parse_OddAsset_IsSkipped_NotAnError(string from, string to)
    {
        var release = Parse(Fixture.Replace(from, to, StringComparison.Ordinal));

        Assert.Equal("0.2.0", release.Version.ToString());
        Assert.DoesNotContain(release.Assets, a => a.Name == "Dydus-0.2.0-setup.exe");
    }

    [Fact]
    public void Hosts_AreGitHubsOnly() =>
        Assert.Equal(["github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"], AppInstallerDownload.Hosts.Order());

    [Fact]
    public void SilentArguments_StartTheInstalledApp() =>
        Assert.Equal(["/VERYSILENT", "/NORESTART", "/LAUNCH=1"], AppInstallerDownload.SilentArguments);
}
