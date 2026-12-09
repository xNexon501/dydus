using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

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

    [Fact]
    public void Describe_NamesFamilyVersionAndDate()
    {
        Assert.Equal("NDIS 10.80.50 (2026-10-05)", RealtekLan.Describe(_ndis));
    }
}
