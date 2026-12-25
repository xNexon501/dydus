using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.Oem;

namespace Dydus.Sources.Tests.Oem;

/// <summary>ASUS' driver list for the Zenbook UX3405MA, recorded 2026-12-25 (<c>tests/fixtures/asus/UX3405MA_Win11.json</c>, some files with a few hardware IDs each).</summary>
public sealed class AsusCatalogTests
{
    private const string Model = "UX3405MA";
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26100);

    private static string Json => Fixtures.Oem("asus", "UX3405MA_Win11.json");

    private static IReadOnlyList<DriverCandidate>? Candidates(string? json = null) => AsusCatalog.Candidates(json ?? Json, Model, _win11);

    [Fact]
    public void Candidates_AreTheDrivers_NotAddOnsGraphicsAndPrograms()
    {
        Assert.Equal(
            ["ASUS Precision TouchPad Driver 16.0.0.41", "Intel Bluetooth Driver 24.30.1.1", "Intel Bluetooth Driver 24.70.0.4", "Intel WLAN Driver 24.70.0.3",
             "Microsoft Effect Pack(MEP) driver 1.0.31.0", "Microsoft Effect Pack(MEP) driver 1.0.41.0"],
            Candidates()!.Select(c => $"{c.Title} {c.Version}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Candidates_ReadAFile()
    {
        var wifi = Candidates()!.Single(c => c.Title == "Intel WLAN Driver");

        Assert.Equal(new Uri("https://dlcdnets.asus.com/pub/ASUS/nb/Image/Driver/Networking/52034/WirelessLan_PIE_DCH_Intel_Z_V24.70.0.3_52034.exe"), wifi.Download!.Url);
        Assert.Equal("WirelessLan_PIE_DCH_Intel_Z_V24.70.0.3_52034", wifi.Id);
        Assert.Equal(32, wifi.Download.Sha256!.Length);
        Assert.False(wifi.Download.SignerOnly);

        // Month first: the INF inside says 07/29/2026.
        Assert.Equal(new DateOnly(2026, 7, 29), wifi.Date);
        Assert.False(wifi.DateIsRelease);
        Assert.Equal((long)(25.5 * (1 << 20)), wifi.SizeBytes);
        Assert.Equal(DeviceKind.Network, PackageNames.KindOf(wifi));
        Assert.All(wifi.HardwareIds, id => Assert.StartsWith(@"PCI\VEN_8086&DEV_", id, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Intel Connectivity Performance Suite Extension Driver", false)]
    [InlineData("ArcSoft AI Camera extension Driver", false)]
    [InlineData("DTS APO driver", false)]
    [InlineData("IntelliGo APO driver(For Realtek)", false)]
    [InlineData("Dolby Atmos driver", false)]
    [InlineData("Cirrus SmartAMP Driver", false)]
    [InlineData("Intel Multiple Voice Assistant (MVA) Driver", false)]
    [InlineData("Parade Retimer Driver", false)]
    [InlineData("Touchpad Firmware Update", false)]
    [InlineData("Realtek Audio Driver (Support Xperi DTS APO)", true)]
    [InlineData("Realtek Audio Driver(Support Dolby APO)", true)]
    [InlineData("AMD Chipset Driver", true)]
    public void Candidates_TitlesOfAddOnsAndFirmware_AreLeftOut(string title, bool isDriver)
    {
        string json = Json.Replace("\"Title\": \"Intel WLAN Driver\"", $"\"Title\": \"{title}\"", StringComparison.Ordinal);

        Assert.Equal(isDriver, Candidates(json)!.Any(c => c.Title == title));
    }

    [Fact]
    public void Candidates_NothingForTheModel_IsNoError()
    {
        Assert.Null(Candidates("""{"Status":"FAIL","Message":"Input string was not in a correct format.","Result":null}"""));
        Assert.Null(Candidates("""{"Status":"SUCCESS","Result":{"Count":0,"Model":"UX3405MA","Obj":[]}}"""));
    }

    [Fact]
    public void Candidates_OfAnotherModel_AreRefused()
    {
        Assert.Throws<SourceException>(() => AsusCatalog.Candidates(Json, "GA403UV", _win11));
        Assert.NotNull(AsusCatalog.Candidates(Json, "ux3405ma", _win11));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("{}")]
    [InlineData("[]")]
    public void Candidates_AnotherFormat_IsAnError(string json) => Assert.Throws<SourceException>(() => Candidates(json));

    [Theory]
    [InlineData("/pub/ASUS/nb/Image/Driver/Networking/52034/", "https://example.com/pub/ASUS/nb/")]
    [InlineData("/pub/ASUS/nb/Image/Driver/Networking/52034/", "/pub/ASUS/../../nb/")]
    [InlineData("/pub/ASUS/nb/Image/Driver/Networking/52034/", "//example.com/pub/ASUS/nb/")]
    [InlineData("/pub/ASUS/nb/Image/Driver/Networking/52034/", "/other/ASUS/nb/")]
    [InlineData("/pub/ASUS/nb/Image/Driver/Networking/52034/", "/pub/ASUS/nb/%2e%2e/")]
    [InlineData("V24.70.0.3_52034.exe", "V24.70.0.3_52034.zip")]
    public void Candidates_AnAddressThatIsNotPlain_IsLeftOut(string from, string to)
    {
        Assert.Contains(from, Json, StringComparison.Ordinal);
        Assert.DoesNotContain(Candidates(Json.Replace(from, to, StringComparison.Ordinal))!, c => c.Title == "Intel WLAN Driver");
    }

    [Fact]
    public void OwnLine_SeveralTitlesForOneDevice_TheInstalledOneCounts()
    {
        static DriverCandidate Lan(string title, string version) => new()
        {
            Source = AsusCatalog.SourceName,
            Id = title + version,
            Title = title,
            Version = DriverVersion.ParseOrNull(version)!.Value,
            Date = new DateOnly(2026, 1, 1),
        };
        DriverCandidate[] listed = [Lan("Realtek Ethernet Controller Driver", "10.49.413.2021"), Lan("Realtek Ethernet Controller Driver", "11.1.1.1"), Lan("Realtek LAN Driver", "1168.13.1.1")];
        var device = Fixtures.DevPcAx210();
        Device With(string version) => device with { Driver = device.Driver! with { Version = version } };

        Assert.Equal(listed[..2], AsusCatalog.OwnLine(With("10.30.1.1"), listed));
        Assert.Equal(listed[2..], AsusCatalog.OwnLine(With("1168.10.1.1"), listed));

        // Nothing says which one is right: no driver, another line, or Windows' general driver, whose 10.0 is no line of a maker.
        var generic = device with { Driver = new InstalledDriver { Version = "10.0.26100.1", Provider = "Microsoft", InfPath = "netgeneric.inf", MatchingDeviceId = @"PCI\CC_0280" } };
        Assert.True(DriverRanker.RunsGeneric(generic));
        Assert.Empty(AsusCatalog.OwnLine(generic, listed));
        Assert.Empty(AsusCatalog.OwnLine(With("9.1.1.1"), listed));
        Assert.Empty(AsusCatalog.OwnLine(device with { Driver = null }, listed));

        // One title only, or two names for one line.
        Assert.Equal(listed[2..], AsusCatalog.OwnLine(With("10.30.1.1"), listed[2..]));
        DriverCandidate[] sameLine = [.. listed[..2], Lan("Realtek LAN Driver", "10.66.1.1")];
        Assert.Equal(sameLine, AsusCatalog.OwnLine(device with { Driver = null }, sameLine));
    }

    [Fact]
    public async Task Fetch_AsksForTheModelAndThisWindows()
    {
        var handler = new FakeHandler(_ => FakeHandler.Html(Json));

        Assert.NotNull(await AsusCatalog.FetchAsync(Model, _win11, handler, null, CancellationToken.None));
        Assert.Contains("model=UX3405MA&cpu=UX3405MA&osid=52", Assert.Single(handler.Requests).Query, StringComparison.Ordinal);
        Assert.Contains("model=A%26B%20C&cpu=A%26B%20C&osid=45", AsusCatalog.ListUri("A&B C", new TargetPlatform("amd64", 10, 0, 19045)).AbsoluteUri, StringComparison.Ordinal);
        Assert.Null(await AsusCatalog.FetchAsync(Model, new TargetPlatform("arm64", 10, 0, 26100), handler, null, CancellationToken.None));
        Assert.Single(handler.Requests);
    }
}
