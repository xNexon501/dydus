using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;

namespace Dydus.Engine.Tests;

/// <summary>
/// The GPU check without the vendors' servers. AMD's <see cref="GpuChecker.Evaluate"/> reads the driver key from the
/// registry, so only NVIDIA and Intel are evaluated here.
/// </summary>
public class GpuCheckerTests
{
    private const string NvidiaHwId = @"PCI\VEN_10DE&DEV_2684&SUBSYS_16F110DE&REV_A1";
    private const string IntelHwId = @"PCI\VEN_8086&DEV_4C8A&SUBSYS_D0001458&REV_04";

    // 32.0.15.6094 is NVIDIA release 560.94.
    private const string Installed = "32.0.15.6094";

    private static GpuDevice Gpu(string hardwareId, string? version = Installed, string provider = "NVIDIA") =>
        GpuDevices.From(new Device
        {
            InstanceId = hardwareId + @"\4&1&0&0008",
            FriendlyName = "GPU",
            ClassName = "Display",
            HardwareIds = [hardwareId],
            Driver = version is null ? null : new InstalledDriver { Provider = provider, Version = version, Date = new DateOnly(2024, 9, 1) },
        })!;

    private static GpuDriverOffer Nvidia(string version) => new()
    {
        Vendor = GpuVendor.Nvidia,
        Channel = GpuChannel.GameReady,
        Title = "GeForce Game Ready Driver",
        Version = version,
        Date = new DateOnly(2026, 11, 1),
        DownloadUrl = new Uri("https://us.download.nvidia.com/x.exe"),
    };

    private static GpuCheck Check(GpuDevice gpu, GpuDriverOffer? offer, GpuUpdateState? state, string? error = null) =>
        new(gpu, GpuChannel.Whql, offer, state, null, error);

    [Fact]
    public void Channels_EachVendorItsOwn_IntelOnlyWhql()
    {
        var channels = new GpuChannels(GpuChannel.Studio, GpuChannel.Optional);

        Assert.Equal(GpuChannel.Studio, channels.For(GpuVendor.Nvidia));
        Assert.Equal(GpuChannel.Optional, channels.For(GpuVendor.Amd));
        Assert.Equal(GpuChannel.Whql, channels.For(GpuVendor.Intel));
        Assert.Equal(new GpuChannels(GpuChannel.GameReady, GpuChannel.Recommended), new GpuChannels());
    }

    [Theory]
    [InlineData(GpuUpdateState.UpdateAvailable, true)]
    [InlineData(GpuUpdateState.NotInstalled, true)]
    [InlineData(GpuUpdateState.UpToDate, false)]
    [InlineData(GpuUpdateState.NoVendorDriver, false)]
    [InlineData(GpuUpdateState.Unknown, false)]
    [InlineData(GpuUpdateState.NotAnUpdateForThisCard, false)]
    [InlineData(GpuUpdateState.CardSpecificDriver, false)]
    [InlineData(null, false)]
    public void Offered_OnlyAnUpdateOrAMissingVendorDriver(GpuUpdateState? state, bool offered)
    {
        var gpu = Gpu(NvidiaHwId);

        Assert.Equal(offered, GpuCheck.Offered(state));
        Assert.Equal(offered, new GpuCheck(gpu, GpuChannel.GameReady, Nvidia("566.36"), state, null, null).HasUpdate);
        Assert.False(new GpuCheck(gpu, GpuChannel.GameReady, null, state, null, null).HasUpdate);
    }

    [Fact]
    public void Evaluate_NewerRelease_UpdateAvailable()
    {
        var check = GpuChecker.Evaluate(Gpu(NvidiaHwId), GpuChannel.GameReady, Nvidia("566.36"), null);

        Assert.Equal(GpuUpdateState.UpdateAvailable, check.State);
        Assert.True(check.HasUpdate);
        Assert.Null(check.AmdReleaseVersion);
        Assert.Null(check.EarlierAttempt);
    }

    [Theory]
    [InlineData("560.94")]
    [InlineData("552.22")]
    public void Evaluate_SameOrOlderRelease_UpToDate(string offered)
    {
        Assert.Equal(GpuUpdateState.UpToDate, GpuChecker.Evaluate(Gpu(NvidiaHwId), GpuChannel.GameReady, Nvidia(offered), null).State);
    }

    [Fact]
    public void Evaluate_LaptopMakersDriver_NotOffered()
    {
        var check = GpuChecker.Evaluate(Gpu(NvidiaHwId, provider: "Dell Inc."), GpuChannel.GameReady, Nvidia("566.36"), null);

        Assert.Equal(GpuUpdateState.NoVendorDriver, check.State);
        Assert.False(check.HasUpdate);
    }

    [Fact]
    public void Evaluate_ReleaseAnEarlierAttemptKeptTheDriverWith_NotOfferedAgain()
    {
        var gpu = Gpu(NvidiaHwId);
        var offer = Nvidia("566.36");
        var kept = new HistoryEntry(
            "20261102-1", DateTimeOffset.UnixEpoch, gpu.Device.InstanceId, "GPU", NvidiaHwId,
            new HistoryDriver(Installed, null, null, null), new HistoryDriver(null, null, null, null), null,
            offer.Name, InstallResult.KeptCurrent, "not better", null);
        var history = new InstallHistory(InstallHistory.CurrentSchemaVersion, [kept]);

        var check = GpuChecker.Evaluate(gpu, GpuChannel.GameReady, offer, history);

        Assert.Equal(GpuUpdateState.NotAnUpdateForThisCard, check.State);
        Assert.Same(kept, check.EarlierAttempt);
        Assert.False(check.HasUpdate);

        // Once the card runs another driver, the release is offered again.
        var updated = GpuChecker.Evaluate(Gpu(NvidiaHwId, "32.0.15.6119"), GpuChannel.GameReady, offer, history);
        Assert.Equal(GpuUpdateState.UpdateAvailable, updated.State);
    }

    [Fact]
    public void PointsToIntel_IntelWithNothingNewer()
    {
        var intel = Gpu(IntelHwId, "31.0.101.5186", "Intel Corporation");

        Assert.True(GpuChecker.PointsToIntel(Check(intel, null, null)));
        Assert.True(GpuChecker.PointsToIntel(Check(intel, Nvidia("1") with { Vendor = GpuVendor.Intel }, GpuUpdateState.UpToDate)));
    }

    [Fact]
    public void PointsToIntel_NotWhenTheCatalogHasAnUpdateOrTheLookupFailed()
    {
        var intel = Gpu(IntelHwId, "31.0.101.5186", "Intel Corporation");
        var offer = Nvidia("1") with { Vendor = GpuVendor.Intel };

        Assert.False(GpuChecker.PointsToIntel(Check(intel, offer, GpuUpdateState.UpdateAvailable)));
        Assert.False(GpuChecker.PointsToIntel(Check(intel, null, null, "the catalog could not be reached")));
    }

    [Fact]
    public void PointsToIntel_NotForALaptopMakersDriver()
    {
        // Intel's tool would replace the maker's customized driver with Intel's generic one.
        var intel = Gpu(IntelHwId, "31.0.101.5186", "Intel Corporation");
        var offer = Nvidia("1") with { Vendor = GpuVendor.Intel };

        Assert.False(GpuChecker.PointsToIntel(Check(intel, offer, GpuUpdateState.CardSpecificDriver)));
        Assert.False(GpuChecker.PointsToIntel(Check(intel, offer, GpuUpdateState.NoVendorDriver)));
    }

    [Fact]
    public void Lines_NameTheReleaseWhenNvidiasTitleHasNoVersion()
    {
        var check = new GpuCheck(Gpu(NvidiaHwId), GpuChannel.GameReady, Nvidia("566.36"), GpuUpdateState.UpdateAvailable, null, null);

        Assert.Contains("GameReady: GeForce Game Ready Driver 566.36 (2026-11-01), UPDATE AVAILABLE", LogLines.Gpu(check));
    }

    [Fact]
    public void PointsToIntel_OnlyIntel()
    {
        Assert.False(GpuChecker.PointsToIntel(Check(Gpu(NvidiaHwId), null, null)));
    }
}
