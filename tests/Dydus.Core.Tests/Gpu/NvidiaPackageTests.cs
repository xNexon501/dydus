using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Gpu;

public class NvidiaPackageTests
{
    private const string Board = @"PCI\VEN_10DE&DEV_1F14&SUBSYS_14321025";
    private const string Chip = @"PCI\VEN_10DE&DEV_1F14";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26200);

    private static DriverInf Inf(string version, string id) => DriverInf.FromFile(InfFile.Parse($"""
        [Version]
        Signature = "$Windows NT$"
        Provider = "NVIDIA"
        Class = Display
        DriverVer = 12/01/2026, {version}

        [Manufacturer]
        "NVIDIA" = NVIDIA_Devices,NTamd64.10.0...17134

        [NVIDIA_Devices.NTamd64.10.0...17134]
        "NVIDIA GeForce RTX 2060" = Section005, {id}

        [Section005]
        """));

    private static string? Mismatch(string version, params (string Name, DriverInf Inf)[] infs) =>
        NvidiaPackage.Mismatch(new Device { InstanceId = Board + @"\4&1", HardwareIds = [Board + "&REV_A1", Board, Chip] }, infs, _win11, version);

    [Fact]
    public void ThePromisedRelease_Passes() =>
        Assert.Null(Mismatch("621.47", ("nv_dispi.inf", Inf("32.0.16.2147", Chip))));

    /// <summary>The case the check is for: an old package, signed by NVIDIA like every other, in the place of the new one.</summary>
    [Theory]
    [InlineData("32.0.15.6636", "566.36")]
    [InlineData("32.0.16.2140", "621.40")]
    [InlineData("32.0.16.2150", "621.50")]
    public void AnotherRelease_IsRefusedWithItsNumber(string inside, string release)
    {
        string? problem = Mismatch("621.47", ("nv_dispi.inf", Inf(inside, Chip)));

        Assert.Contains(release, problem, StringComparison.Ordinal);
        Assert.Contains("621.47", problem, StringComparison.Ordinal);
    }

    /// <summary>The INFs here are from 2026-12-01.</summary>
    [Theory]
    [InlineData("NVIDIA", "2026-12-02", false)]
    [InlineData("NVIDIA", "2026-12-01", true)]
    [InlineData("NVIDIA", null, true)]
    [InlineData("Microsoft", "2026-12-24", true)]
    public void AHigherNumberFromAnOlderBranch_IsRefusedByItsOwnDate(string provider, string? installed, bool passes)
    {
        var card = new Device
        {
            InstanceId = Board + @"\4&1",
            HardwareIds = [Board, Chip],
            Driver = new InstalledDriver { Provider = provider, Version = "32.0.15.8200", Date = installed is null ? null : DateOnly.ParseExact(installed, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) },
        };

        Assert.Equal(passes, NvidiaPackage.Mismatch(card, [("nv_dispi.inf", Inf("32.0.16.2147", Chip))], _win11, "621.47") is null);
    }

    [Fact]
    public void AVersionThatIsNoNvidiaRelease_IsRefused() =>
        Assert.NotNull(Mismatch("621.47", ("nv_dispi.inf", Inf("32.0.16.12147", Chip))));

    [Fact]
    public void OnlyTheInfThatWindowsWouldPickCounts()
    {
        Assert.Null(Mismatch("621.47", ("nv_dispi.inf", Inf("32.0.15.6636", Chip)), ("nvaci.inf", Inf("32.0.16.2147", Board))));
        Assert.NotNull(Mismatch("621.47", ("nv_dispi.inf", Inf("32.0.16.2147", Chip)), ("nvaci.inf", Inf("32.0.15.6636", Board))));
    }

    [Fact]
    public void APackageForOtherCards_IsRefused()
    {
        Assert.Contains("no driver for this card", Mismatch("621.47", ("nv_dispi.inf", Inf("32.0.16.2147", @"PCI\VEN_10DE&DEV_2684"))), StringComparison.Ordinal);
        Assert.Contains("no driver for this card", Mismatch("621.47"), StringComparison.Ordinal);
    }
}
