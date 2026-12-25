using System.IO.Compression;
using System.Net;
using System.Text;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Sources.Intel;

namespace Dydus.Sources.Tests.Intel;

/// <summary>Intel's driver list, recorded 2026-12-25 (<c>tests/fixtures/intel/software-configurations.json</c>, 11 of 34 entries, descriptions taken out).</summary>
public sealed class IntelDriverListTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);
    private static readonly TargetPlatform _win10 = new("amd64", 10, 0, 19045);

    private static string Json => Fixtures.Oem("intel", "software-configurations.json");

    private static IReadOnlyList<IntelListing> Parse(string? json = null, TargetPlatform? platform = null) =>
        IntelDriverList.Parse(Encoding.UTF8.GetBytes(json ?? Json), platform ?? _win11);

    private static Device Bluetooth() => Fixtures.DevPcDevices().First(d => d.HardwareIds.Contains(@"USB\VID_8087&PID_0032"));

    private static Device Pci(string id, Guid? cls = null) => new() { InstanceId = id + "\\1", HardwareIds = [id], CompatibleIds = [], ClassGuid = cls };

    [Fact]
    public void Parse_TakesOnlyIntelsOwnWiFiBluetoothGraphicsAndNpuSetups()
    {
        // Not wired network, the Killer suite and the performance suite.
        Assert.Equal(["774201", "823060", "929187", "932829", "932855", "933079", "934571", "934965"], Parse().Select(p => p.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void KindIsGone_WhenIntelCallsItsFilesSomethingElse()
    {
        var renamed = Parse(Json.Replace("BT-", "Bluetooth-", StringComparison.Ordinal));
        var graphics = Pci(@"PCI\VEN_8086&DEV_4680&SUBSYS_00000000&REV_0C", new Guid("4d36e968-e325-11ce-bfc1-08002be10318")) with { ClassName = "Display" };

        Assert.Null(IntelDriverList.KindIsGone(Bluetooth(), Parse(), _win11));
        Assert.Contains("Bluetooth", IntelDriverList.KindIsGone(Bluetooth(), renamed, _win11)?.Message, StringComparison.Ordinal);
        Assert.Null(IntelDriverList.KindIsGone(graphics, renamed, _win11));
        Assert.NotNull(IntelDriverList.KindIsGone(graphics, [], _win11));
        Assert.Null(IntelDriverList.KindIsGone(Bluetooth(), renamed, new TargetPlatform("amd64", 10, 0, 19045)));
        Assert.Null(IntelDriverList.KindIsGone(Pci(@"PCI\VEN_8086&DEV_7D1D&CC_1200"), [], _win11));
    }

    [Fact]
    public void Parse_Graphics_HasAPlainTitleAndTheInfsOwnIds()
    {
        var package = Parse().Single(p => p.Id == "934571");
        var driver = Assert.Single(package.Drivers);

        Assert.Equal("Intel® 11th - 14th Gen Processor Graphics", package.Title);
        Assert.Equal(("Display", "32.0.101.7095", true), (driver.Class, driver.Version.ToString(), driver.ExactIds));
        Assert.Equal("8A8774930EE56965D365DF6F9734B00B46578EA7", Convert.ToHexString(package.Download.Sha1!));
        Assert.Equal(775_606_216, package.SizeBytes);
    }

    /// <summary>The list names neither the NPU driver's version nor the right hash (Intel replaced the file later).</summary>
    [Fact]
    public void Parse_TheNpu_HasTheVersionOfItsFileName_AndNoHash()
    {
        var package = Parse().Single(p => p.Id == "933079");

        Assert.Equal("32.0.100.5600", Assert.Single(package.Drivers).Version.ToString());
        Assert.Null(package.Download.Sha1);
        Assert.True(package.Download.SignerOnly);

        // A name without a version is left out, not guessed.
        Assert.DoesNotContain(Parse(Json.Replace("npu_win_32.0.100.5600.exe", "npu_win_new.exe", StringComparison.Ordinal)), p => p.Id == "933079");
    }

    /// <summary>The NPU driver is listed from 23H2 on, the graphics driver from 21H2 and Windows 10 22H2, Wi-Fi from the first Windows 10.</summary>
    [Fact]
    public void Parse_TheOldestWindowsAFileIsListedFor()
    {
        int Min(string id, TargetPlatform platform) => Parse(platform: platform).Single(p => p.Id == id).MinOsBuild;

        Assert.Equal((22631, 22000, 19045), (Min("933079", _win11), Min("934571", _win11), Min("934571", _win10)));
        Assert.Equal((22000, 10240), (Min("932829", _win11), Min("932829", _win10)));

        // Only for a release DYDUŚ doesn't know: newer than all it knows.
        string json = Json.Replace("windows-11-2", "windows-11-3", StringComparison.Ordinal);
        Assert.Equal(26301, Parse(json).Single(p => p.Id == "933079").MinOsBuild);
    }

    [Theory]
    [InlineData("56A0", "10208086", new[] { @"PCI\VEN_8086&DEV_56A0&SUBSYS_10208086", @"PCI\VEN_8086&DEV_56A0" })]
    [InlineData("56A0", "99991458", new[] { @"PCI\VEN_8086&DEV_56A0" })]
    [InlineData("46A6", "0B041028", new[] { @"PCI\VEN_8086&DEV_46A6" })]
    public void For_AGraphicsCard_NamesOnlyTheIdsTheInfHas(string chip, string board, string[] expected)
    {
        string id = $@"PCI\VEN_8086&DEV_{chip}";
        var card = new Device { InstanceId = id + "\\1", HardwareIds = [$"{id}&SUBSYS_{board}&REV_08", $"{id}&SUBSYS_{board}", $"{id}&CC_030000"], CompatibleIds = [$"{id}&REV_08", id] };

        var found = Assert.Single(IntelDriverList.For(card, Parse(), _win11));

        Assert.Equal(expected, found.HardwareIds);
        Assert.True(found is { ExactIds: true, DateIsRelease: true });
    }

    [Fact]
    public void Parse_ReadsAnEntry()
    {
        var package = Parse().Single(p => p.Id == "932829");

        Assert.Equal(new DateOnly(2026, 12, 8), package.Released);
        Assert.Equal(new Uri("https://downloadmirror.intel.com/932829/BT-24.90.0-64UWD-Win10-Win11.exe"), package.Download.Url);
        Assert.Equal("BT-24.90.0-64UWD-Win10-Win11.exe", package.Download.FileName);
        Assert.Equal("3F009F14D11A183253B28C8D0C6D7D9807ACB8C7", Convert.ToHexString(package.Download.Sha1!));
        Assert.Null(package.Download.Sha256);
        Assert.True(package.Download.SignerOnly);
        Assert.Equal(72017120, package.SizeBytes);
        Assert.Equal("www.intel.com", package.Page!.Host);
        Assert.DoesNotContain('*', package.Title);
    }

    [Fact]
    public void Parse_TakesTheFileAndTheVersionOfThisWindows()
    {
        // The entry also has a 32-bit setup with a lower version.
        foreach (var platform in new[] { _win11, _win10 })
        {
            var package = Parse(platform: platform).Single(p => p.Id == "823060");

            Assert.Equal("WiFi-23.40.0-Driver64-Win10-Win11.exe", package.Download.FileName);
            Assert.Equal("19.51.50.2", Assert.Single(package.Drivers).Version.ToString());
        }

        Assert.Empty(Parse(platform: new TargetPlatform("arm64", 10, 0, 26300)));
    }

    [Fact]
    public void For_TheDevPcsAdapters_FindsTheirDrivers()
    {
        var bluetooth = Assert.Single(IntelDriverList.For(Bluetooth(), Parse(), _win11));
        var wifi = Assert.Single(IntelDriverList.For(Fixtures.DevPcAx210(), Parse(), _win11));

        Assert.Equal(("932829", "24.90.0.3"), (bluetooth.Id, bluetooth.Version.ToString()));
        Assert.Equal(("932855", "24.90.0.3"), (wifi.Id, wifi.Version.ToString()));
        Assert.True(bluetooth.DateIsRelease);

        // As exact as the installed driver, which matched the revision, although the list names only the chip.
        Assert.Equal(UpdateStatus.UpdateAvailable, DriverRanker.Check(Bluetooth(), _win11, [bluetooth]).Status);
        Assert.Equal(UpdateStatus.UpdateAvailable, DriverRanker.Check(Fixtures.DevPcAx210(), _win11, [wifi]).Status);
    }

    [Fact]
    public void For_ACardOfAPcMaker_FindsNothing()
    {
        // The list has Wi-Fi drivers for Intel's own cards only (subsystem ...8086).
        Assert.Empty(IntelDriverList.For(Pci(@"PCI\VEN_8086&DEV_2725&SUBSYS_00241028&REV_1A"), Parse(), _win11));
    }

    [Theory]
    [InlineData("VID_8087&PID_0032", @"USB\VID_8087&PID_0032&REV_0000", true)]
    [InlineData("VID_8087&PID_0032", @"USB\vid_8087&pid_0032", true)]
    [InlineData("VID_8087&PID_0032", @"USB\VID_8087&PID_00321", false)]
    [InlineData("VID_8087&PID_0032", @"PCI\VID_8087&PID_0032", false)]
    [InlineData("VEN_8086&DEV_2725&SUBSYS_*8086", @"PCI\VEN_8086&DEV_2725&SUBSYS_00208086&REV_1A", true)]
    [InlineData("VEN_8086&DEV_2725&SUBSYS_*8086", @"PCI\VEN_8086&DEV_2725&SUBSYS_00201A56", false)]
    [InlineData("VEN_8086&DEV_2725&SUBSYS_*8086", @"PCI\VEN_8086&DEV_2725&CC_028000", false)]
    [InlineData("VEN_8086&DEV_2725&SUBSYS_*8086", @"PCI\VEN_8086&DEV_2725", false)]
    [InlineData("VEN_8086&DEV_095A&SUBSYS_*&REV_59", @"PCI\VEN_8086&DEV_095A&SUBSYS_50108086&REV_59", true)]
    [InlineData("VEN_8086&DEV_095A&SUBSYS_*&REV_59", @"PCI\VEN_8086&DEV_095A&SUBSYS_50108086&REV_61", false)]
    [InlineData("VEN_8086", @"PCI\VEN_8086&DEV_2725", false)]
    [InlineData("VEN_*8*6&DEV_2725", @"PCI\VEN_8086&DEV_2725", false)]
    [InlineData(@"{1392777D-8FD5-4F17-B1BD-A03F96DBFF19}\INTEL_ICPS", @"PCI\VEN_8086&DEV_2725", false)]
    public void Matches_ComparesPartByPart(string pattern, string id, bool expected) => Assert.Equal(expected, IntelDriverList.Matches(pattern, id));

    [Fact]
    public void MayList_OnlyWithAWirelessAdapterOfIntel()
    {
        Assert.True(IntelDriverList.MayList(Bluetooth()));
        Assert.True(IntelDriverList.MayList(Fixtures.DevPcAx210()));

        // Without a driver it has no class yet.
        Assert.True(IntelDriverList.MayList(Fixtures.DevPcAx210() with { ClassGuid = null, Driver = null }));
        Assert.False(IntelDriverList.MayList(Pci(@"PCI\VEN_8086&DEV_43E0&SUBSYS_1C3A1458", new Guid("4d36e97d-e325-11ce-bfc1-08002be10318"))));
        Assert.False(IntelDriverList.MayList(Pci(@"PCI\VEN_8086&DEV_15F3&CC_020000", RealtekLan.NetClass)));
        Assert.False(IntelDriverList.MayList(Pci(@"PCI\VEN_10EC&DEV_8168", RealtekLan.NetClass)));
    }

    [Fact]
    public void MayList_AnNpu_WithAndWithoutItsDriver()
    {
        var npu = Pci(@"PCI\VEN_8086&DEV_7D1D&CC_120000");

        Assert.True(IntelDriverList.MayList(npu));
        Assert.True(IntelDriverList.MayList(npu with { ClassGuid = new Guid("f01a9d53-3ff6-48d2-9f97-c8a7004be10c") }));
    }

    [Theory]
    [InlineData("https://downloadmirror.intel.com/932829/BT-", "http://downloadmirror.intel.com/932829/BT-")]
    [InlineData("https://downloadmirror.intel.com/932829/BT-", "https://downloadmirror.intel.com.example.com/932829/BT-")]
    [InlineData("https://downloadmirror.intel.com/932829/BT-", "https://downloadmirror.intel.com:8443/932829/BT-")]
    [InlineData("932829/BT-24.90.0-64UWD-Win10-Win11.exe", "932829/BT-24.90.0-64UWD-Win10-Win11.msi")]
    [InlineData("932829/BT-24.90.0-64UWD-Win10-Win11.exe", "932829/Setup.exe")]
    [InlineData("3f009f14d11a183253b28c8d0c6d7d9807acb8c7", "")]
    public void Parse_AFileItCantTrust_IsLeftOut(string from, string to)
    {
        Assert.Contains(from, Json, StringComparison.Ordinal);
        Assert.DoesNotContain(Parse(Json.Replace(from, to, StringComparison.Ordinal)), p => p.Id == "932829");
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("[1, null]")]
    [InlineData("[{\"Id\": 1}]")]
    public void Parse_AnotherFormat_IsAnError(string json) => Assert.Throws<SourceException>(() => Parse(json));

    [Fact]
    public async Task Fetch_ReadsTheListOutOfTheZip()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Zip("software-configurations.json", "\uFEFF" + Json)) });

        var packages = await IntelDriverList.FetchAsync(_win11, handler, null, CancellationToken.None);

        Assert.Equal(8, packages.Count);
        Assert.Equal([IntelDriverList.ListUri], handler.Requests);
    }

    /// <summary>The check turns a <see cref="SourceException"/> into a note; anything else would end it.</summary>
    [Fact]
    public async Task Fetch_AConnectionThatBreaksOff_IsASourceError_AfterOneMoreTry()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BrokenStream()) });

        await Assert.ThrowsAsync<SourceException>(() => IntelDriverList.FetchAsync(_win11, handler, null, CancellationToken.None));
        Assert.Equal(2, handler.Requests.Count);
    }

    private sealed class BrokenStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("connection reset");
    }

    [Fact]
    public void Unzip_NoListOrNoZip_IsAnError()
    {
        Assert.Throws<SourceException>(() => IntelDriverList.Unzip(Zip("DSARules.dll", "MZ")));
        Assert.Throws<SourceException>(() => IntelDriverList.Unzip("<html>"u8.ToArray()));
    }

    private static byte[] Zip(string name, string text)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry(name).Open());
            writer.Write(text);
        }

        return output.ToArray();
    }
}
