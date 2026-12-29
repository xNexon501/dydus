using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Drivers;

public sealed class RealtekLanTests
{
    private static readonly RealtekLanRelease _ndis = new(RealtekLanFamily.Ndis, "10.80.50", 80, new DateOnly(2026, 10, 5));
    private static readonly RealtekLanRelease _cx = new(RealtekLanFamily.NetAdapterCx, "11.031.50", 31, new DateOnly(2026, 10, 5));
    private static readonly RealtekLanRelease[] _both = [_ndis, _cx];

    private static Device Lan(string? version, string hardwareId = @"PCI\VEN_10EC&DEV_8168&SUBSYS_E0001458&REV_15", Guid? classGuid = null) => new()
    {
        InstanceId = @"PCI\VEN_10EC&DEV_8168&SUBSYS_E0001458&REV_15\01000000684CE00000",
        FriendlyName = "Realtek PCIe GbE Family Controller",
        ClassGuid = classGuid ?? RealtekLan.NetClass,
        HardwareIds = [hardwareId],
        Driver = version is null ? null : new InstalledDriver { Version = version },
    };

    [Theory]
    [InlineData("10.76.1209.2025", RealtekLanFamily.Ndis, 76)]
    [InlineData("10.80.1003.2026", RealtekLanFamily.Ndis, 80)]
    [InlineData("1168.22.1118.2024", RealtekLanFamily.NetAdapterCx, 22)]
    [InlineData("1125.33.50.909", RealtekLanFamily.NetAdapterCx, 33)]
    [InlineData("1110.34.1007.2026", RealtekLanFamily.NetAdapterCx, 34)]
    public void InstalledLine_KnownShapes(string version, RealtekLanFamily family, int line)
    {
        Assert.Equal((family, line), RealtekLan.InstalledLine(version));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("9.1.410.2015")]
    [InlineData("11.31.1003.2026")]
    [InlineData("10")]
    [InlineData("not a version")]
    public void InstalledLine_OtherShapes_AreNotGuessed(string? version)
    {
        Assert.Null(RealtekLan.InstalledLine(version));
    }

    [Theory]
    [InlineData("10.76.1209.2025", "10.80.50")]
    [InlineData("1168.22.1118.2024", "11.031.50")]
    public void Compare_OlderLine_GivesTheNoteForItsFamily(string installed, string offered)
    {
        var note = Assert.Single(RealtekLan.Compare([Lan(installed)], _both));

        Assert.Equal(installed, note.InstalledVersion);
        Assert.Equal(offered, note.Release.PackageVersion);
    }

    [Theory]
    [InlineData("10.80.1003.2026")]
    [InlineData("10.81.101.2027")]
    [InlineData("1168.31.1003.2026")]
    [InlineData("9.1.410.2015")]
    [InlineData(null)]
    public void Compare_SameOrNewerOrUnknown_GivesNoNote(string? installed)
    {
        Assert.Empty(RealtekLan.Compare([Lan(installed)], _both));
    }

    [Fact]
    public void Compare_FamilyNotListed_GivesNoNote()
    {
        // A NetAdapterCx driver is never compared with the NDIS line.
        Assert.Empty(RealtekLan.Compare([Lan("1168.22.1118.2024")], [_ndis]));
    }

    [Theory]
    [InlineData(@"PCI\VEN_8086&DEV_15F3&SUBSYS_00008086&REV_03", null)]
    [InlineData(@"USB\VID_0BDA&PID_8153&REV_3000", null)]
    [InlineData(@"PCI\VEN_10EC&DEV_8168&SUBSYS_E0001458&REV_15", "4d36e96c-e325-11ce-bfc1-08002be10318")]
    public void Compare_NotARealtekPciNetworkAdapter_GivesNoNote(string hardwareId, string? classGuid)
    {
        var device = Lan("10.76.1209.2025", hardwareId, classGuid is null ? null : new Guid(classGuid));

        Assert.Empty(RealtekLan.Compare([device], _both));
    }

    private static readonly DateOnly _today = new(2026, 12, 24);

    /// <summary>A device with a maker's driver (or, without "oem", with the one from Windows).</summary>
    private static Device Installed(string? version, string date = "2025-12-24", string inf = "oem1.inf") => Lan(version) is var lan && version is null
        ? lan
        : lan with { Driver = new InstalledDriver { Version = version, Date = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), InfPath = inf } };

    private static string[] Worth(Device device, params string[] listed) =>
        [.. RealtekLan.WorthOpening(device, listed.Select(v => DriverVersion.ParseOrNull(v)!.Value), _today).Select(v => v.ToString())];

    [Fact]
    public void WorthOpening_StaysInTheDriversOwnLine_NewestFirst_NoMoreThanTwo()
    {
        string[] listed = ["1168.31.50.603", "1166.31.603.2026", "1168.31.603.2026", "10.80.407.2026", "1168.31.603.2026", "1168.30.508.2026", "1168.28.1224.2025"];

        Assert.Equal(["1168.31.603.2026", "1168.31.50.603"], Worth(Installed("1168.28.1224.2025"), listed));
        Assert.Equal(["10.80.407.2026"], Worth(Installed("10.50.511.2021", "2013-05-11"), listed));
    }

    /// <summary>An old driver whose line has nothing newer: that line has ended for the chip.</summary>
    [Theory]
    [InlineData("8.20.815.2013", "2013-08-15", "1168.31.603.2026")]
    [InlineData("10.80.407.2026", "2026-04-07", null)]
    [InlineData("10.80.407.2026", "2024-12-23", "1168.31.603.2026")]
    [InlineData("10.80.407.2026", "2024-12-24", null)]
    public void WorthOpening_AnotherLine_OnlyForAnOldDriverWithNothingNewerInItsOwn(string installed, string date, string? expected) =>
        Assert.Equal(expected is null ? [] : [expected], Worth(Installed(installed, date), "1168.31.603.2026", "10.80.407.2026").Take(1));

    [Fact]
    public void WorthOpening_NoDriverOrTheOneFromWindows_TakesTheHighest()
    {
        Assert.Equal("1168.31.603.2026", Worth(Installed(null), "10.80.407.2026", "1168.31.603.2026")[0]);
        Assert.Equal("1168.31.603.2026", Worth(Installed("10.40.1.1", inf: "rt640x64.inf"), "10.80.407.2026", "1168.31.603.2026")[0]);
    }

    [Fact]
    public void WorthOpening_NothingNewer_OrAnUnknownInstalledDriver_OpensNothing()
    {
        Assert.Empty(Worth(Installed("1168.31.603.2026", "2013-01-01"), "1168.31.603.2026", "10.80.407.2026"));
        Assert.Empty(Worth(Installed("not a version"), "1168.31.603.2026"));
        Assert.Empty(Worth(Installed(null) with { DriverUnread = true }, "1168.31.603.2026"));
    }

    [Fact]
    public void Wired_AndTheIdOfItsChip()
    {
        var wired = Lan("1168.28.1224.2025") with { CompatibleIds = [@"PCI\VEN_10EC&DEV_8168&REV_15", @"PCI\VEN_10EC&DEV_8168", @"PCI\VEN_10EC&CC_0200"] };
        var wifi = Lan("6001.15.123.3") with { CompatibleIds = [@"PCI\VEN_10EC&DEV_B852", @"PCI\VEN_10EC&CC_0280"] };

        Assert.True(RealtekLan.IsWired(wired));
        Assert.True(RealtekLan.IsWired(wired with { ClassGuid = null, Driver = null }));
        Assert.False(RealtekLan.IsWired(wired with { ClassGuid = Guid.Empty }));
        Assert.False(RealtekLan.IsWired(wifi));
        Assert.Equal(@"PCI\VEN_10EC&DEV_8168", RealtekLan.ChipId(wired));
        Assert.Null(RealtekLan.ChipId(Lan("1168.28.1224.2025")));
    }

    /// <summary>The adapter of issue #21: Realtek's build without power saving, from realtek.com.</summary>
    private static Device WithoutPowerSaving(string version = "1168.31.20.603", string? originalInf = "rt68cx21x64sta.inf") => Lan(version) with
    {
        CompatibleIds = [@"PCI\VEN_10EC&DEV_8168", @"PCI\VEN_10EC&CC_0200"],
        Driver = new InstalledDriver { Version = version, Date = new DateOnly(2026, 6, 3), InfPath = "oem74.inf", OriginalInf = originalInf, MatchingDeviceId = @"PCI\VEN_10EC&DEV_8168&SUBSYS_E0001458&REV_15" },
    };

    private static DriverCandidate Offered(string version) => new()
    {
        Source = "Microsoft Update Catalog",
        Id = version,
        Title = "Realtek Net Driver Update",
        Provider = "Realtek",
        Version = DriverVersion.ParseOrNull(version)!.Value,
        Date = new DateOnly(2026, 11, 25),
        Architectures = ["amd64"],
        MinOsBuild = 26100,
        HardwareIds = [@"PCI\VEN_10EC&DEV_8168&SUBSYS_E0001458&REV_15"],
    };

    private static readonly TargetPlatform _windows11 = new("amd64", 10, 0, 26200);

    [Theory]
    [InlineData("1168.31.20.603", "rt68cx21x64sta.inf", true)]
    [InlineData("1168.31.20.603", null, true)]
    [InlineData("1168.31.603.2026", "RT68CX21X64STA.INF", true)]
    [InlineData("10.80.20.1003", null, true)]
    [InlineData("1168.31.603.2026", "rt68cx21x64.inf", false)]
    [InlineData("1168.31.50.603", null, false)]
    [InlineData("9.1.20.2015", null, false)]
    public void LacksPowerSaving_ByTheNameOfTheInfOrTheVersion(string version, string? originalInf, bool expected) =>
        Assert.Equal(expected, RealtekLan.LacksPowerSaving(WithoutPowerSaving(version, originalInf)));

    [Theory]
    [InlineData("1168.31.603.2026")]
    [InlineData("1168.34.1125.2026")]
    [InlineData("1168.34.50.1125")]
    public void Check_WithoutPowerSaving_IsNeverOfferedTheBuildWithIt(string offered)
    {
        var check = DriverRanker.Check(WithoutPowerSaving(), _windows11, [Offered(offered)]);

        Assert.Equal(UpdateStatus.UpToDate, check.Status);
        Assert.Equal(RejectReason.OtherBuild, Assert.Single(check.Rejected).Reason);
        Assert.Empty(Worth(WithoutPowerSaving(), offered));
    }

    [Fact]
    public void Check_EachBuildGetsItsOwnUpdate()
    {
        var with = WithoutPowerSaving("1168.31.603.2026", "rt68cx21x64.inf");
        DriverCandidate[] both = [Offered("1168.34.20.1125"), Offered("1168.34.1125.2026")];

        Assert.Equal("1168.34.20.1125", DriverRanker.Check(WithoutPowerSaving(), _windows11, both).Best?.Candidate.Id);
        Assert.Equal("1168.34.1125.2026", DriverRanker.Check(with, _windows11, both).Best?.Candidate.Id);
    }

    /// <summary>Once the package is unpacked, the name of its INF counts like that of the installed driver.</summary>
    [Fact]
    public void Check_AnInfOfTheOtherBuild_WithAnOrdinaryVersion_IsRecognized()
    {
        var with = WithoutPowerSaving("1168.31.603.2026", "rt68cx21x64.inf");
        var package = Offered("1168.34.1125.2026") with { InfName = "rt68cx21x64sta.inf" };

        Assert.NotNull(DriverRanker.Check(WithoutPowerSaving(), _windows11, [package]).Best);
        Assert.Equal(RejectReason.OtherBuild, Assert.Single(DriverRanker.Check(with, _windows11, [package]).Rejected).Reason);
    }

    [Fact]
    public void Check_NoDriverOrTheOneFromWindows_OrARestore_TakesEitherBuild()
    {
        var none = WithoutPowerSaving() with { Driver = null };
        var windows = WithoutPowerSaving() with { Driver = new InstalledDriver { Version = "10.0.1.1", InfPath = "rt640x64.inf" } };

        Assert.NotNull(DriverRanker.Check(none, _windows11, [Offered("1168.34.20.1125")]).Best);
        Assert.NotNull(DriverRanker.Check(windows, _windows11, [Offered("1168.34.20.1125")]).Best);
        Assert.NotNull(DriverRanker.Check(WithoutPowerSaving(), _windows11, [Offered("1168.34.1125.2026")], replaceGeneric: true).Best);
    }

    [Fact]
    public void Compare_WithoutPowerSaving_NamesTheRowOfThatBuild()
    {
        var same = new RealtekLanRelease(RealtekLanFamily.NetAdapterCx, "11.034.20", 34, new DateOnly(2026, 12, 23), PowerSaving: false);
        var other = same with { PackageVersion = "11.035.50", Line = 35, PowerSaving = true };

        Assert.Equal(same, Assert.Single(RealtekLan.Compare([WithoutPowerSaving()], [other, same])).Release);
        Assert.Empty(RealtekLan.Compare([WithoutPowerSaving()], [other]));
    }

    [Fact]
    public void Describe_NamesFamilyVersionAndDate()
    {
        Assert.Equal("NDIS 10.80.50 (2026-10-05)", RealtekLan.Describe(_ndis));
    }
}
