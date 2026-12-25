using Dydus.Core;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Sources;
using Dydus.Sources.Intel;
using Dydus.Sources.MicrosoftCatalog;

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
        Assert.False(GpuChecker.PointsToIntel(Check(intel, null, null) with { NotChecked = true }));
        Assert.False(GpuChecker.PointsToIntel(Check(intel, Nvidia("1") with { Vendor = GpuVendor.Intel }, GpuUpdateState.UpToDate)));
    }

    private const string Chip = @"PCI\VEN_8086&DEV_4C8A";
    private const string Board = @"PCI\VEN_8086&DEV_4C8A&SUBSYS_D0001458";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);

    /// <summary>A PC on Intel's general driver 31.0.101.5186, or without one.</summary>
    private static GpuDevice GeneralIntel(bool driver = true)
    {
        var gpu = Gpu(IntelHwId, "31.0.101.5186", "Intel Corporation");
        return gpu with
        {
            Device = gpu.Device with { HardwareIds = [IntelHwId, Board], CompatibleIds = [Chip], Driver = driver ? gpu.Device.Driver! with { MatchingDeviceId = Chip } : null },
        };
    }

    private static readonly GpuChecker.IntelAnswer _intelsList = new(
        [new IntelListing(
            "934571", "Intel Graphics", new DateOnly(2026, 12, 4), new PackageDownload(new Uri("https://downloadmirror.intel.com/934571/gfx_win_101.7095.exe"), "gfx_win_101.7095.exe", null, null) { SignerOnly = true },
            null, null, 22000, [new IntelListedDriver("Display", new DriverVersion(32, 0, 101, 7095), ["VEN_8086&DEV_4C8A"], ExactIds: true)])],
        null);

    private static DriverCandidate FromCatalog(ushort build, string id) => new()
    {
        Source = "Microsoft Update Catalog",
        Id = "6f1c4a2e-0000-4000-8000-000000000001",
        Title = "Intel Corporation Display Driver Update",
        Version = new DriverVersion(32, 0, 101, build),
        Date = new DateOnly(2026, 6, 16),
        Architectures = ["amd64"],
        MinOsBuild = 22000,
        HardwareIds = [id],
    };

    private static GpuCheck IntelCheck(GpuDevice gpu, IReadOnlyList<DriverCandidate> catalog, SourceException? catalogError = null, GpuChecker.IntelAnswer? intel = null, params HistoryEntry[] history) =>
        GpuChecker.IntelCheck(gpu, _win11, new CatalogLookup(catalog, catalogError), intel ?? _intelsList, new InstallHistory(InstallHistory.CurrentSchemaVersion, history), null);

    private static HistoryEntry Attempt(string source, string version, InstallResult result, int daysAgo = 1, string? unusableIn = null) => new(
        "1", DateTimeOffset.Now.AddDays(-daysAgo), GeneralIntel().Device.InstanceId, "GPU", IntelHwId, new HistoryDriver("31.0.101.5186", null, null, null), new HistoryDriver(version, null, null, null), null,
        source, result, "why", null)
    {
        UnusableIn = unusableIn,
    };

    [Fact]
    public void Intel_BothSourcesAreRankedTogether()
    {
        Assert.Equal("Intel", IntelCheck(GeneralIntel(), [FromCatalog(7088, Chip)]).Offer!.DownloadFrom);
        Assert.Equal("Microsoft Update Catalog", IntelCheck(GeneralIntel(), [FromCatalog(7088, Board)]).Offer!.DownloadFrom);
        Assert.Equal("Microsoft Update Catalog", IntelCheck(GeneralIntel(driver: false), [FromCatalog(4502, Board)]).Offer!.DownloadFrom);
    }

    /// <summary>The catalog may have the board's own driver, which would be a downgrade once Intel's general one is in.</summary>
    [Fact]
    public void Intel_TheGeneralDriver_WaitsUntilTheCatalogHasAnswered()
    {
        var failed = new SourceException("busy");

        Assert.Equal("busy", IntelCheck(GeneralIntel(driver: false), [], failed).Error);
        Assert.Equal("busy", IntelCheck(GeneralIntel(), [FromCatalog(7088, Chip)], failed).Error);
        Assert.True(IntelCheck(GeneralIntel(), [FromCatalog(7088, Board)], failed).HasUpdate);

        // Intel's list with the very board needs no catalog.
        var package = _intelsList.Packages[0];
        var forTheBoard = _intelsList with { Packages = [package with { Drivers = [package.Drivers[0] with { Patterns = ["VEN_8086&DEV_4C8A&SUBSYS_D0001458"] }] }] };
        Assert.True(IntelCheck(GeneralIntel(), [], failed, forTheBoard).HasUpdate);
    }

    [Fact]
    public void Intel_AFailedListWithNothingNewerInTheCatalog_IsNotUpToDate()
    {
        var failed = new GpuChecker.IntelAnswer([], new SourceException("no answer"));

        Assert.Equal("no answer", IntelCheck(GeneralIntel(), [], null, failed).Error);
        Assert.Equal("no answer", IntelCheck(GeneralIntel(), [FromCatalog(5000, Chip) with { Version = new DriverVersion(31, 0, 101, 5186) }], null, failed).Error);
        Assert.True(IntelCheck(GeneralIntel(), [FromCatalog(7088, Chip)], null, failed).HasUpdate);
    }

    [Fact]
    public void Intel_APackageThatFailedACheck_IsLeftOutForAWeek_AndTheCardSaysSo()
    {
        var unusable = Attempt("Intel 934571", "32.0.101.7095", InstallResult.Failed, unusableIn: ProductInfo.Version);

        var nothingElse = IntelCheck(GeneralIntel(), [], history: unusable);
        Assert.Same(unusable, nothingElse.LeftOut);
        Assert.Null(nothingElse.Offer);
        Assert.Contains(LogLines.Gpu(nothingElse), l => l.Contains("tried again after a week", StringComparison.Ordinal));

        Assert.Equal("Microsoft Update Catalog", IntelCheck(GeneralIntel(), [FromCatalog(7088, Chip)], history: unusable).Offer!.DownloadFrom);
        Assert.Equal("Intel", IntelCheck(GeneralIntel(), [], history: Attempt("Intel 934571", "32.0.101.7095", InstallResult.Failed, daysAgo: 9, ProductInfo.Version)).Offer!.DownloadFrom);
    }

    [Fact]
    public void Intel_ADriverWindowsKeptOut_DoesNotHideTheOtherSources()
    {
        var kept = Attempt("Microsoft Update Catalog 6f1c4a2e-0000-4000-8000-000000000001", "32.0.101.7088", InstallResult.KeptCurrent);

        Assert.Equal("Intel", IntelCheck(GeneralIntel(), [FromCatalog(7088, Board)], history: kept).Offer!.DownloadFrom);

        // With nothing else the card still says what was tried.
        var alone = IntelCheck(GeneralIntel(), [FromCatalog(7088, Board)], null, new([], null), kept);
        Assert.Equal(GpuUpdateState.NotAnUpdateForThisCard, alone.State);
        Assert.Same(kept, alone.EarlierAttempt);
    }

    [Fact]
    public void AfterRun_AnIntelDriverThatWasOnlyShown_IsNotOfferedWhenTheCardsDriverChanged()
    {
        var gpu = GeneralIntel() with { };
        var shown = new GpuCheck(gpu, GpuChannel.Whql, Nvidia("32.0.101.7095") with { Vendor = GpuVendor.Intel, Channel = GpuChannel.Whql }, GpuUpdateState.CardSpecificDriver, null, null);
        var now = gpu.Device with { Driver = gpu.Device.Driver! with { Version = "31.0.101.5333" } };

        var after = Assert.Single(GpuChecker.AfterRun([shown], [], [], [now], new InstallHistory(InstallHistory.CurrentSchemaVersion, [])));

        Assert.False(after.HasUpdate);
        Assert.True(after.NotChecked);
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

    private static GpuDevice Card(string hardwareId, string instance, string provider) =>
        GpuDevices.From(new Device
        {
            InstanceId = hardwareId + instance,
            FriendlyName = "GPU",
            ClassName = "Display",
            HardwareIds = [hardwareId],
            Driver = new InstalledDriver { Provider = provider, Version = "32.0.21025.1024", Date = new DateOnly(2026, 8, 1) },
        })!;

    private static GpuDriverOffer Amd() => new()
    {
        Vendor = GpuVendor.Amd,
        Channel = GpuChannel.Recommended,
        Title = "AMD Software",
        Version = "26.12.1",
        Date = new DateOnly(2026, 12, 1),
        DownloadUrl = new Uri("https://drivers.amd.com/x.exe"),
    };

    private const string Radeon = @"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C1";
    private const string RadeonOfAnotherBrand = @"PCI\VEN_1002&DEV_73BF&SUBSYS_0E3A1002&REV_C1";
    private const string OldRelease = "25.10.45.29-261112a";
    private const string NewRelease = "25.10.45.31-261201a";

    private static GpuCheck Amd(int slot, string? release = OldRelease, GpuUpdateState? state = GpuUpdateState.UpdateAvailable, string hardwareId = Radeon) =>
        new(Card(hardwareId, $@"\6&{slot}&0&0008", "Advanced Micro Devices, Inc."), GpuChannel.Recommended, Amd() with { InternalBuild = NewRelease }, state, release, null);

    /// <summary>Windows puts the driver on both: one tick, one download, and both cards are in the question.</summary>
    [Fact]
    public void TwoAmdCardsOfOneModel_AreOfferedTogether_EvenFromTwoBrands()
    {
        var checks = GpuChecker.WithOtherCards([Amd(1), Amd(2, hardwareId: RadeonOfAnotherBrand)]);

        Assert.All(checks, c => Assert.True(c.HasUpdate));
        Assert.Equal([checks[1].Gpu.Device.InstanceId], checks[0].PackageAlsoFor);
        Assert.True(GpuChecker.GoesInWith(checks[0], checks[1]));
        Assert.True(GpuChecker.GoesInWith(checks[1], checks[0]));
        Assert.Equal([checks[1].Gpu], GpuChecker.AlsoUpdated(checks[0], checks, [checks[0]]));
        Assert.Empty(GpuChecker.AlsoUpdated(checks[0], checks, checks));
    }

    /// <summary>A Radeon and a processor with AMD graphics get the same file, but each its own install.</summary>
    [Theory]
    [InlineData(@"PCI\VEN_1002&DEV_744C&SUBSYS_52011849&REV_C8")]
    [InlineData(@"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C3")]
    public void AmdCardsOfTwoModels_HaveNothingToDoWithEachOther(string other)
    {
        var checks = GpuChecker.WithOtherCards([Amd(1), Amd(2, "25.10.99.1-1", GpuUpdateState.UpToDate, other)]);

        Assert.True(checks[0].HasUpdate);
        Assert.Empty(checks[0].PackageAlsoFor);
        Assert.False(GpuChecker.GoesInWith(checks[0], checks[1]));
        Assert.Empty(GpuChecker.AlsoUpdated(checks[0], checks, [checks[0]]));
    }

    /// <summary>Never a downgrade, also not on the card nobody asked about. Said before 1 GB is downloaded.</summary>
    [Theory]
    [InlineData("25.10.46.01-261205a", GpuUpdateState.UpToDate)]
    [InlineData(null, GpuUpdateState.Unknown)]
    [InlineData(OldRelease, GpuUpdateState.NotAnUpdateForThisCard)]
    public void AnAmdTwinThatHasToKeepItsDriver_IsInTheWay(string? release, GpuUpdateState state)
    {
        var checks = GpuChecker.WithOtherCards([Amd(1), Amd(2, release, state)]);

        Assert.Equal((GpuUpdateState.OtherCardInTheWay, "GPU"), (checks[0].State!.Value, checks[0].InTheWay));
        Assert.False(checks[0].HasUpdate);
        Assert.Equal(state, checks[1].State);
        Assert.Contains("Windows would also put it on the other GPU", string.Join(" ", LogLines.Gpu(checks[0])), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAmdTwinWithThisReleaseAlready_IsNotInTheWay_AndNotInTheQuestion()
    {
        var checks = GpuChecker.WithOtherCards([Amd(1), Amd(2, NewRelease, GpuUpdateState.UpToDate)]);

        Assert.True(checks[0].HasUpdate);
        Assert.Empty(GpuChecker.AlsoUpdated(checks[0], checks, [checks[0]]));
        Assert.False(GpuChecker.GoesInWith(checks[0], checks[1]));
    }

    /// <summary>AMD did not answer for the second card; Windows updates it all the same, so the question names it.</summary>
    [Fact]
    public void AnAmdTwinWhoseLookupFailed_IsInTheQuestion()
    {
        var checks = GpuChecker.WithOtherCards([Amd(1), Amd(2, state: null) with { Offer = null, Error = "no answer" }]);

        Assert.True(checks[0].HasUpdate);
        Assert.Equal([checks[1].Gpu], GpuChecker.AlsoUpdated(checks[0], checks, [checks[0]]));
    }

    private static HistoryEntry AmdEntry(GpuCheck check, InstallResult result) => new(
        "id", DateTimeOffset.UnixEpoch, check.Gpu.Device.InstanceId, "GPU", Radeon,
        new HistoryDriver("32.0.21025.1024", null, "AMD", "oem1.inf"), new HistoryDriver("32.0.21046.1001", null, "AMD", "oem2.inf"), null, check.Offer!.Name, result, null, null);

    [Fact]
    public void AfterRun_TheAmdTwinThatNobodyChose_IsUpToDateToo()
    {
        var checks = GpuChecker.WithOtherCards([Amd(1), Amd(2)]);

        var after = GpuChecker.AfterRun(checks, [checks[0]], [AmdEntry(checks[0], InstallResult.Installed), AmdEntry(checks[1], InstallResult.RebootRequired)], null, InstallHistory.Empty);

        Assert.All(after, c => Assert.Equal((GpuUpdateState.UpToDate, "26.12.1", NewRelease), (c.State!.Value, c.AmdVersion, c.AmdReleaseVersion)));
    }

    /// <summary>The package showed only once it was unpacked that it is no update for the twin: from then on the check says so.</summary>
    [Fact]
    public void AfterRun_ThePackageWasNoUpdateForTheAmdTwin_TheOfferIsGone()
    {
        var checks = GpuChecker.WithOtherCards([Amd(1), Amd(2)]);

        var after = GpuChecker.AfterRun(checks, checks, [AmdEntry(checks[0], InstallResult.Failed), AmdEntry(checks[1], InstallResult.KeptCurrent)], null, InstallHistory.Empty);

        Assert.Equal([GpuUpdateState.OtherCardInTheWay, GpuUpdateState.NotAnUpdateForThisCard], after.Select(c => c.State!.Value));
    }

    [Fact]
    public void TwoNvidiaCardsWithOnePackage_GoTogether()
    {
        var checks = GpuChecker.WithOtherCards([Waiting(1), Waiting(2), Waiting(3, "582.10") with { Offer = Nvidia("582.10") with { DownloadUrl = new Uri("https://us.download.nvidia.com/legacy.exe") } }]);

        Assert.True(GpuChecker.GoesInWith(checks[0], checks[1]));
        Assert.False(GpuChecker.GoesInWith(checks[0], checks[2]));
    }

    [Fact]
    public void NvidiaCards_CanBeTickedInAScan_OnlyWhenOnePackageIsForAll()
    {
        var older = Waiting(3, "582.10") with { Offer = Nvidia("582.10") with { DownloadUrl = new Uri("https://us.download.nvidia.com/legacy.exe") } };
        var noDriver = new GpuCheck(Card(4, Installed), GpuChannel.GameReady, null, null, null, null);
        static bool[] CanTick(params GpuCheck[] checks) => [.. GpuChecker.WithOtherCards(checks).Select(c => GpuChecker.CanTickInScan(c, checks.Select(o => o.Gpu)))];

        Assert.Equal([true], CanTick(Waiting(1)));
        Assert.Equal([true, true], CanTick(Waiting(1), Waiting(2)));
        Assert.Equal([false, false, false], CanTick(Waiting(1), Waiting(2), older));
        Assert.Equal([false, false], CanTick(Waiting(1), noDriver));
        Assert.Equal([true, true], CanTick(Waiting(1), Amd(2)));
    }

    /// <summary>NVIDIA did not answer for the second card: its setup changes it all the same, and the question names it.</summary>
    [Fact]
    public void AnNvidiaCardWhoseLookupFailed_DoesNotStopTheTick()
    {
        var checks = GpuChecker.WithOtherCards([Waiting(1), Waiting(2) with { Offer = null, State = null, Error = "no answer" }]);

        Assert.True(GpuChecker.CanTickInScan(checks[0], checks.Select(c => c.Gpu)));
        Assert.Equal([checks[1].Gpu], GpuChecker.AlsoUpdated(checks[0], checks, [checks[0]]));
    }

    private static GpuDevice Card(int number, string version) =>
        Gpu(NvidiaHwId, version) is var gpu ? gpu with { Device = gpu.Device with { InstanceId = $@"PCI\card\{number}" } } : null!;

    private static HistoryEntry Installed621(int number, string source = "GeForce Game Ready Driver 621.47", InstallResult result = InstallResult.Installed) => new(
        $"id-{number}", DateTimeOffset.UnixEpoch, $@"PCI\card\{number}", "GPU", NvidiaHwId,
        new HistoryDriver(Installed, null, "NVIDIA", "oem1.inf"), new HistoryDriver("32.0.16.2147", null, "NVIDIA", "oem2.inf"), null, source, result, null, null);

    private static GpuCheck Waiting(int number, string offered = "621.47") => Check(Card(number, Installed), Nvidia(offered), GpuUpdateState.UpdateAvailable) with { Channel = GpuChannel.GameReady };

    /// <summary>NVIDIA's setup did both cards; the other one's row must not offer the same 1 GB again.</summary>
    [Fact]
    public void AfterRun_TheOtherCardTheSetupChanged_IsUpToDateToo()
    {
        var checks = new[] { Waiting(1), Waiting(2) };

        var after = GpuChecker.AfterRun(checks, [checks[0]], [Installed621(1), Installed621(2)], [Card(1, "32.0.16.2147").Device, Card(2, "32.0.16.2147").Device], InstallHistory.Empty);

        Assert.All(after, c => Assert.Equal((GpuUpdateState.UpToDate, "32.0.16.2147"), (c.State!.Value, c.Gpu.Device.Driver!.Version)));
    }

    [Fact]
    public void AfterRun_ACardThatWasLeftAlone_KeepsItsOffer()
    {
        var checks = new[] { Waiting(1), Waiting(2) };

        var after = GpuChecker.AfterRun(checks, [checks[0]], [Installed621(1)], [Card(1, "32.0.16.2147").Device, checks[1].Gpu.Device], InstallHistory.Empty);

        Assert.Equal(GpuUpdateState.UpToDate, after[0].State);
        Assert.True(after[1].HasUpdate);
        Assert.Same(checks[1].Gpu, after[1].Gpu);
    }

    /// <summary>The other card was offered a newer release than the one that went in: that one is still an update.</summary>
    [Fact]
    public void AfterRun_AnotherReleaseWasOfferedForTheOtherCard_IsComparedAgain()
    {
        var checks = new[] { Waiting(1), Waiting(2, "630.10") };

        var after = GpuChecker.AfterRun(checks, [checks[0]], [Installed621(1), Installed621(2)], [Card(1, "32.0.16.2147").Device, Card(2, "32.0.16.2147").Device], InstallHistory.Empty);

        Assert.Equal((GpuUpdateState.UpdateAvailable, "32.0.16.2147"), (after[1].State!.Value, after[1].Gpu.Device.Driver!.Version));
    }

    [Fact]
    public void AfterRun_TheDevicesCanNotBeRead_TheEntriesSayWhatIsIn()
    {
        var after = Assert.Single(GpuChecker.AfterRun([Waiting(1)], [Waiting(1)], [Installed621(1, result: InstallResult.RebootRequired)], null, InstallHistory.Empty));

        Assert.Equal((GpuUpdateState.UpToDate, "32.0.16.2147"), (after.State!.Value, after.Gpu.Device.Driver!.Version));
    }

    [Fact]
    public void AfterRun_Failed_TheOfferStays()
    {
        var after = Assert.Single(GpuChecker.AfterRun([Waiting(1)], [Waiting(1)], [Installed621(1, result: InstallResult.Failed)], [Card(1, Installed).Device], InstallHistory.Empty));

        Assert.True(after.HasUpdate);
    }

    [Fact]
    public void AlsoUpdated_TheOtherNvidiaCardsTheSetupChanges_NotTheOnesInTheQuestionAlready()
    {
        var card = Waiting(1);
        var other = Waiting(2);
        var unasked = Waiting(3) with { Offer = null, State = null, Error = "no answer" };
        var intel = Check(Gpu(IntelHwId, "32.0.101.1", "Intel Corporation"), null, null);

        Assert.Equal([other.Gpu, unasked.Gpu], GpuChecker.AlsoUpdated(card, [card, other, unasked, intel], [card]));
        Assert.Equal([unasked.Gpu], GpuChecker.AlsoUpdated(card, [card, other, unasked, intel], [card, other]));
        Assert.Empty(GpuChecker.AlsoUpdated(intel, [card, intel], [intel]));
    }

    [Fact]
    public void AlsoUpdated_NotACardWithTheDriverAlready_NorOneNvidiaHasAnotherFileFor()
    {
        var card = Waiting(1);
        var upToDate = Check(Card(2, "32.0.16.2147"), Nvidia("621.47"), GpuUpdateState.UpToDate);
        var older = Check(Card(3, Installed), Nvidia("582.10") with { DownloadUrl = new Uri("https://us.download.nvidia.com/older.exe") }, GpuUpdateState.UpdateAvailable);
        var none = Check(Card(4, Installed), null, null);

        Assert.Empty(GpuChecker.AlsoUpdated(card, [card, upToDate, older, none], [card]));
    }

    /// <summary>Two cards, one package: an older driver on one of them is never the price for an update of the other.</summary>
    [Theory]
    [InlineData("32.0.16.2550", "NVIDIA", GpuUpdateState.OtherCardInTheWay)]
    [InlineData("32.0.15.6094", "Contoso", GpuUpdateState.OtherCardInTheWay)]
    [InlineData("32.0.16.2147", "NVIDIA", GpuUpdateState.UpdateAvailable)]
    public void WithOtherCards_TheSamePackageWouldReplaceANewerDriverOrAMakersOwn_IsNotOffered(string version, string provider, GpuUpdateState expected)
    {
        var other = Check(Card(2, version) is var card ? card with { Device = card.Device with { Driver = card.Device.Driver! with { Provider = provider } } } : null!, Nvidia("621.47"), GpuUpdateState.UpToDate);

        var checks = GpuChecker.WithOtherCards([Waiting(1), other]);

        Assert.Equal(expected, checks[0].State);
        Assert.Equal(expected == GpuUpdateState.OtherCardInTheWay ? "GPU" : null, checks[0].InTheWay);
        Assert.Equal([other.Gpu.Device.InstanceId], checks[0].PackageAlsoFor);
        Assert.Equal(GpuUpdateState.UpToDate, checks[1].State);
    }

    /// <summary>A new card and an old one that only gets drivers of an older branch: each has its own file, neither blocks the other.</summary>
    [Fact]
    public void WithOtherCards_ACardOfAnOlderBranch_KeepsItsUpdate()
    {
        var legacy = Waiting(1, "582.10") with { Offer = Nvidia("582.10") with { DownloadUrl = new Uri("https://us.download.nvidia.com/legacy.exe") } };
        var modern = Check(Card(2, "32.0.16.2147"), Nvidia("621.47"), GpuUpdateState.UpToDate);

        var checks = GpuChecker.WithOtherCards([legacy, modern]);

        Assert.True(checks[0].HasUpdate);
        Assert.Empty(checks[0].PackageAlsoFor);
    }

    /// <summary>The card in the way got rid of its newer driver: the offer is back without a new check.</summary>
    [Fact]
    public void AfterRun_TheOtherCardIsNoLongerInTheWay_TheOfferIsBack()
    {
        var other = Check(Card(2, "32.0.16.2550"), Nvidia("621.47"), GpuUpdateState.UpToDate) with { Channel = GpuChannel.GameReady };
        var checks = GpuChecker.WithOtherCards([Waiting(1), other]);
        Assert.False(checks[0].HasUpdate);

        var after = GpuChecker.AfterRun(checks, [], [], [checks[0].Gpu.Device, Card(2, Installed).Device], InstallHistory.Empty);

        Assert.All(after, c => Assert.Equal(GpuUpdateState.UpdateAvailable, c.State));
    }
}
