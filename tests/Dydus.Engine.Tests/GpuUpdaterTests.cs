using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine.Tests;

/// <summary>
/// The history entry of a vendor GPU install. Rollback compares the card's driver with the entry's new version, so
/// which version the entry names is pinned here.
/// </summary>
public sealed class GpuUpdaterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dydus-test-").FullName;
    private readonly HistoryFile _history;

    public GpuUpdaterTests() => _history = HistoryFile.OpenUnchecked(Path.Combine(_dir, "history.json"));

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static readonly GpuDriverOffer _offer = new()
    {
        Vendor = GpuVendor.Nvidia,
        Channel = GpuChannel.GameReady,
        Title = "GeForce Game Ready Driver",
        Version = "621.40",
        Date = new DateOnly(2026, 11, 20),
    };

    private static Device Card(string version) => new()
    {
        InstanceId = "PCI\\VEN_10DE&DEV_2684\\4&1",
        FriendlyName = "NVIDIA GeForce RTX 4090",
        ClassName = "Display",
        HardwareIds = ["PCI\\VEN_10DE&DEV_2684&SUBSYS_00000000", "PCI\\VEN_10DE&DEV_2684"],
        Driver = new InstalledDriver { Version = version, Date = new DateOnly(2026, 10, 1), Provider = "NVIDIA", InfPath = "oem12.inf" },
    };

    private HistoryEntry Entry(InstallResult result, Device? after) =>
        GpuUpdater.Entry(_history, Card("32.0.15.8000"), _offer, result, null, new RestorePointHandle(9, true), "C:\\backup\\1", "id-1", after);

    [Fact]
    public void DriverChanged_EntryNamesTheDevicesOwnVersion()
    {
        var entry = Entry(InstallResult.Installed, Card("32.0.16.2140"));

        Assert.Equal("32.0.16.2140", entry.New.Version);
        Assert.Equal("oem12.inf", entry.New.InfName);
        Assert.Equal("32.0.15.8000", entry.Old.Version);
        Assert.Equal("GeForce Game Ready Driver 621.40", entry.Source);
        Assert.Equal("PCI\\VEN_10DE&DEV_2684&SUBSYS_00000000", entry.MatchedId);
        Assert.Equal(9L, entry.RestorePoint);
        Assert.Equal("id-1", entry.Id);
    }

    [Fact]
    public void RestartNeeded_DriverNotChangedYet_NoNewVersion()
    {
        // WHY empty: the new driver becomes active only after the restart; rollback then accepts any newer driver.
        var entry = Entry(InstallResult.RebootRequired, Card("32.0.15.8000"));

        Assert.Equal(new HistoryDriver(null, null, null, null, "621.40"), entry.New);
    }

    [Theory]
    [InlineData(InstallResult.Failed)]
    [InlineData(InstallResult.KeptCurrent)]
    public void DriverNotChanged_EntryNamesTheVendorsRelease(InstallResult result)
    {
        var entry = Entry(result, Card("32.0.15.8000"));

        Assert.Equal(new HistoryDriver("621.40", new DateOnly(2026, 11, 20), null, null), entry.New);
    }

    [Fact]
    public void CardGoneAfterTheInstall_EntryNamesTheVendorsRelease()
    {
        Assert.Equal("621.40", Entry(InstallResult.Failed, after: null).New.Version);
    }

    [Theory]
    [InlineData(43u, "Windows reports a problem with the device now (Code 43: device reported a problem). Restart Windows; if the problem stays, roll back this update")]
    [InlineData(31u, "Windows reports a problem with the device now (Code 31: driver could not be loaded). Restart Windows; if the problem stays, roll back this update")]
    [InlineData(22u, null)]
    [InlineData(14u, null)]
    [InlineData(56u, null)]
    [InlineData(null, null)]
    public void ProblemAfterInstall_NamesTheCode_UnlessItSaysNothingAboutTheDriver(uint? code, string? warning) =>
        Assert.Equal(warning, GpuUpdater.ProblemAfterInstall(Card("32.0.15.8000"), Card("32.0.16.2147") with { ProblemCode = code }));

    [Fact]
    public void ProblemAfterInstall_NoDriverBefore_NoRollbackToSuggest() =>
        Assert.Equal(
            "Windows reports a problem with the device now (Code 43: device reported a problem). Restart Windows first",
            GpuUpdater.ProblemAfterInstall(Card("1") with { Driver = null }, Card("32.0.16.2147") with { ProblemCode = 43 }));

    [Fact]
    public void ProblemAfterInstall_CardGone_Nothing() => Assert.Null(GpuUpdater.ProblemAfterInstall(Card("32.0.15.8000"), null));

    /// <summary>A card is ticked like the other updates, but not right after the user took that very release back.</summary>
    [Fact]
    public void RolledBackRelease_IsNotTickedAgain_ANewerOneIs()
    {
        var check = new GpuCheck(GpuDevices.From(Card("32.0.15.8000"))!, GpuChannel.GameReady, _offer, GpuUpdateState.UpdateAvailable, null, null);
        var installed = Entry(InstallResult.Installed, Card("32.0.16.2140"));
        _history.Add(installed);
        Assert.False(GpuUpdater.WasRolledBack(_history.Current, check));

        _history.Add(installed with { Id = "id-2", Result = InstallResult.RolledBack, Source = Rollback.SourcePrefix + "id-1" });
        Assert.True(GpuUpdater.WasRolledBack(_history.Current, check));
        Assert.False(GpuUpdater.WasRolledBack(_history.Current, check with { Offer = _offer with { Version = "622.10" } }));

        _history.Add(installed with { Id = "id-3" });
        Assert.False(GpuUpdater.WasRolledBack(_history.Current, check));
    }
}
