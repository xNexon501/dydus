using Dydus.Core.Gpu;
using Dydus.Core.Hardware;

namespace Dydus.Core.Tests.Gpu;

public class GpuUpdateRuleTests
{
    // RX 6800 XT on the dev PC: ReleaseVersion as AMD wrote it into the driver key (Adrenalin 26.11.2, RDNA2 branch).
    private const string DevPcAmdRelease = "25.10.45.29-261112a-206089C-AMD-Software-Adrenalin-Edition";

    private static Device Gpu(string? provider, string? version, string? date) => new()
    {
        InstanceId = @"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C1\0",
        Driver = provider is null ? null : new InstalledDriver
        {
            Provider = provider,
            Version = version,
            Date = date is null ? null : DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture),
        },
    };

    private static GpuDriverOffer Amd(string internalBuild, string date = "2026-11-18") => new()
    {
        Vendor = GpuVendor.Amd,
        Channel = GpuChannel.Recommended,
        Title = "AMD Software: Adrenalin Edition 26.11.2",
        Version = "26.11.2",
        InternalBuild = internalBuild,
        Date = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture),
        DownloadUrl = new Uri("https://www2.ati.com/drivers/x.exe"),
    };

    private static GpuDriverOffer Nvidia(string version, string date = "2026-11-24") => new()
    {
        Vendor = GpuVendor.Nvidia,
        Channel = GpuChannel.GameReady,
        Title = "GeForce Game Ready Driver",
        Version = version,
        Date = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture),
        DownloadUrl = new Uri("https://us.download.nvidia.com/x.exe"),
    };

    [Fact]
    public void Amd_SameBuild_IsUpToDate() =>
        Assert.Equal(
            GpuUpdateState.UpToDate,
            GpuUpdateRule.Evaluate(Amd(DevPcAmdRelease), Gpu("Advanced Micro Devices, Inc.", "32.0.21045.29003", "2026-11-17"), DevPcAmdRelease));

    [Fact]
    public void Amd_NewerBuild_IsAnUpdate() =>
        Assert.Equal(
            GpuUpdateState.UpdateAvailable,
            GpuUpdateRule.Evaluate(Amd("25.10.45.31-261201a-1C"), Gpu("Advanced Micro Devices, Inc.", "32.0.21045.29003", "2026-11-17"), DevPcAmdRelease));

    [Fact]
    public void Amd_OlderBuild_IsNeverOffered() =>
        Assert.Equal(
            GpuUpdateState.UpToDate,
            GpuUpdateRule.Evaluate(Amd("25.10.45.26-261109a-206029E"), Gpu("Advanced Micro Devices, Inc.", "32.0.21045.29003", "2026-11-17"), DevPcAmdRelease));

    [Fact]
    public void Amd_NewerBuildWithAnOlderDate_IsNotOffered() =>
        Assert.Equal(
            GpuUpdateState.UpToDate,
            GpuUpdateRule.Evaluate(Amd("25.10.45.31-1", "2026-11-01"), Gpu("Advanced Micro Devices, Inc.", "32.0.21045.29003", "2026-11-17"), DevPcAmdRelease));

    /// <summary>Another card of the model gets the driver too: an update for it, or the one it has, and never anything else.</summary>
    [Theory]
    [InlineData("25.10.45.29-261112a", "Advanced Micro Devices, Inc.", true)]
    [InlineData("25.10.45.31-261201a", "Advanced Micro Devices, Inc.", true)]
    [InlineData("25.10.46.01-261205a", "Advanced Micro Devices, Inc.", false)]
    [InlineData(null, "Advanced Micro Devices, Inc.", false)]
    [InlineData(null, "Microsoft", true)]
    [InlineData("25.10.45.29-261112a", "Contoso", false)]
    public void Amd_MayGetWithAnother_NeverOverANewerDriverOrAMakersOwn(string? installed, string provider, bool may) =>
        Assert.Equal(may, GpuUpdateRule.MayGetWithAnother(Amd("25.10.45.31-261201a-1C", "2026-12-01"), Gpu(provider, "32.0.21045.29003", "2026-11-17"), installed));

    [Fact]
    public void Amd_WithoutReleaseVersion_IsUnknown() =>
        Assert.Equal(
            GpuUpdateState.Unknown,
            GpuUpdateRule.Evaluate(Amd(DevPcAmdRelease), Gpu("Advanced Micro Devices, Inc.", "32.0.21045.29003", "2026-11-17"), null));

    [Theory]
    [InlineData(null)]
    [InlineData("Microsoft")]
    [InlineData(" microsoft ")]
    public void BasicDisplayOrNoDriver_IsNotInstalled(string? provider)
    {
        // Right after DDU the card runs Microsoft Basic Display Adapter: the vendor's package is offered as an install.
        Assert.Equal(GpuUpdateState.NotInstalled, GpuUpdateRule.Evaluate(Amd(DevPcAmdRelease), Gpu(provider, "10.0.26100.1", "2006-06-21"), null));
        Assert.Equal(GpuUpdateState.NotInstalled, GpuUpdateRule.Evaluate(Nvidia("621.40"), Gpu(provider, "10.0.26100.1", "2006-06-21"), null));

        // Windows did not say which driver it is.
        var unread = Gpu(provider, "10.0.26100.1", "2006-06-21") with { DriverUnread = true };
        Assert.Equal(GpuUpdateState.Unknown, GpuUpdateRule.Evaluate(Nvidia("621.40"), unread, null));
        Assert.False(GpuUpdateRule.MayGetWithAnother(Nvidia("621.40"), unread, null));
    }

    [Theory]
    [InlineData("Lenovo")]
    [InlineData("Microsoft Corporation Basic")]
    [InlineData("")]
    public void ADriverFromAnotherProvider_IsNotOffered(string provider) =>
        // A laptop maker's package (or anything unknown) is never replaced by the vendor's generic package by default.
        Assert.Equal(GpuUpdateState.NoVendorDriver, GpuUpdateRule.Evaluate(Nvidia("621.40"), Gpu(provider, "31.0.15.5000", "2025-01-01"), null));

    [Theory]
    [InlineData("32.0.15.6636", GpuUpdateState.UpdateAvailable)]
    [InlineData("32.0.16.2140", GpuUpdateState.UpToDate)]
    [InlineData("32.0.16.2210", GpuUpdateState.UpToDate)]
    public void Nvidia_ComparesTheNvidiaNumber(string installed, GpuUpdateState expected) =>
        Assert.Equal(expected, GpuUpdateRule.Evaluate(Nvidia("621.40"), Gpu("NVIDIA", installed, "2026-01-01"), null));

    [Fact]
    public void Nvidia_UnreadableInstalledVersion_IsUnknown() =>
        Assert.Equal(GpuUpdateState.Unknown, GpuUpdateRule.Evaluate(Nvidia("621.40"), Gpu("NVIDIA", "32.0.15.66360", "2026-01-01"), null));

    private static GpuDriverOffer Intel(string version, string date = "2026-06-16") => new()
    {
        Vendor = GpuVendor.Intel,
        Channel = GpuChannel.Whql,
        Title = $"Intel Corporation Display Driver Update ({version})",
        Version = version,
        Date = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture),
    };

    [Theory]
    [InlineData("32.0.101.7088", GpuUpdateState.UpdateAvailable)]
    [InlineData("32.0.101.7085", GpuUpdateState.UpToDate)]
    [InlineData("32.0.101.6987", GpuUpdateState.UpToDate)]
    [InlineData("n/a", GpuUpdateState.Unknown)]
    public void Intel_ComparesTheDriverVersion(string offered, GpuUpdateState expected) =>
        Assert.Equal(expected, GpuUpdateRule.Evaluate(Intel(offered), Gpu("Intel Corporation", "32.0.101.7085", "2026-03-03"), null));

    [Fact]
    public void Intel_NewerVersionWithAnOlderDate_IsNotOffered() =>
        Assert.Equal(
            GpuUpdateState.UpToDate,
            GpuUpdateRule.Evaluate(Intel("32.0.101.7088", "2026-01-01"), Gpu("Intel Corporation", "32.0.101.7085", "2026-03-03"), null));

    [Theory]
    [InlineData(null, true)]
    [InlineData("Microsoft", true)]
    [InlineData("NVIDIA", false)]
    [InlineData("Acer Incorporated", false)]
    public void HasNoVendorDriver_OnlyWithoutOneOrWithWindowsOwn(string? provider, bool expected) =>
        Assert.Equal(expected, GpuUpdateRule.HasNoVendorDriver(Gpu(provider, "10.0.26100.1", "2006-06-21")));

    [Theory]
    [InlineData(null, false)]
    [InlineData("Microsoft", false)]
    [InlineData("NVIDIA", true)]
    [InlineData("Acer Incorporated", false)]
    public void RunsVendorDriver_OnlyTheMakersOwn(string? provider, bool expected)
    {
        var device = Gpu(provider, "32.0.16.2147", "2026-11-01") with { ClassName = "Display", HardwareIds = [@"PCI\VEN_10DE&DEV_2786"] };
        Assert.Equal(expected, GpuUpdateRule.RunsVendorDriver(GpuDevices.From(device)!));
    }
}
