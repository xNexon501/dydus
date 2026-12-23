using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;

namespace Dydus.Core.Tests.History;

public class CatalogRefusalTests
{
    private const string Id = @"USB\VID_1B21&PID_3242\1";

    private static Device Dev(string? version, string id = Id) => new()
    {
        InstanceId = id,
        HardwareIds = [@"USB\VID_1B21&PID_3242"],
        Driver = version is null ? null : new InstalledDriver { Version = version },
    };

    private static DriverCandidate Offer(string version, string source = DriverCandidate.WindowsUpdateSourceName) => new()
    {
        Source = source,
        Id = "another-id",
        Title = "X",
        Version = DriverVersion.ParseOrNull(version)!.Value,
        Date = new DateOnly(2026, 1, 1),
    };

    private static HistoryEntry Entry(InstallResult result = InstallResult.KeptCurrent, string source = "Microsoft Update Catalog d3843c72-2bc0-451b-8bc7-05a114b78447") => new(
        "1", DateTimeOffset.UnixEpoch, Id, "X", @"USB\VID_1B21&PID_3242",
        new HistoryDriver("10.0.26100.1150", null, "Microsoft", "usbxhci.inf"),
        new HistoryDriver("1.16.65.3", null, "ASMedia", null),
        null, source, result, "Windows ranked the new driver as not better and kept the current one", null);

    [Theory]
    [InlineData(DriverCandidate.WindowsUpdateSourceName)]
    [InlineData("Microsoft Update Catalog")]
    public void TheSameVersionOnTheSameDriver_IsFound(string source) =>
        Assert.NotNull(CatalogRefusal.Find([Entry()], Dev("10.0.26100.1150"), Offer("1.16.65.3", source)));

    [Fact]
    public void ANewerVersion_AnotherDriverOrDevice_IsOfferedAgain()
    {
        Assert.Null(CatalogRefusal.Find([Entry()], Dev("10.0.26100.1150"), Offer("1.16.66.0")));
        Assert.Null(CatalogRefusal.Find([Entry()], Dev("10.0.26100.2000"), Offer("1.16.65.3")));
        Assert.Null(CatalogRefusal.Find([Entry()], Dev("10.0.26100.1150", Id + "2"), Offer("1.16.65.3")));
        Assert.Null(CatalogRefusal.Find([Entry()], Dev(null), Offer("1.16.65.3")));
    }

    /// <summary>Without it every scan would offer the next older one of the maker's drivers in the place of Windows' general one.</summary>
    [Fact]
    public void AnOlderVersionThanTheRefusedOne_IsFoundToo()
    {
        Assert.NotNull(CatalogRefusal.Find([Entry()], Dev("10.0.26100.1150"), Offer("1.16.60.1")));
        Assert.Null(CatalogRefusal.Find([Entry(InstallResult.Failed)], Dev("10.0.26100.1150"), Offer("1.16.60.1")));

        // Newer than the installed one: an offer of its own, whatever happened to a still newer one.
        var refused = Entry() with { New = new HistoryDriver("12.0.0.2", null, "ASMedia", null) };
        Assert.Null(CatalogRefusal.Find([refused], Dev("10.0.26100.1150"), Offer("12.0.0.1")));
    }

    [Theory]
    [InlineData(InstallResult.Failed)]
    [InlineData(InstallResult.Installed)]
    public void OnlyAKeptDriverCounts(InstallResult result) =>
        Assert.Null(CatalogRefusal.Find([Entry(result)], Dev("10.0.26100.1150"), Offer("1.16.65.3")));

    [Theory]
    [InlineData("Windows reported success, but the device still runs 10.0.26100.1150", true)]
    [InlineData("Download failed: timeout", false)]
    [InlineData("the device is no longer present", false)]
    [InlineData(null, false)]
    public void AFailureThatEndsTheSameWayEveryTime_Counts(string? message, bool expected) =>
        Assert.Equal(expected, CatalogRefusal.Find([Entry(InstallResult.Failed) with { Message = message }], Dev("10.0.26100.1150"), Offer("1.16.65.3")) is not null);

    [Theory]
    [InlineData(@"the package only has an add-on, not a driver, (extension INF) for USB\X")]
    [InlineData("netwtw.inf leaves this device out (ExcludeID)")]
    public void APackageWithNoDriverForTheDevice_CountsForThatUpdateOnly(string message)
    {
        // The maker's real driver can have the same version under another update ID.
        const string Update = "d3843c72-2bc0-451b-8bc7-05a114b78447";
        var entry = Entry(InstallResult.Failed) with { Message = message };

        Assert.NotNull(CatalogRefusal.Find([entry], Dev("10.0.26100.1150"), Offer("1.16.65.3") with { Id = Update }));
        Assert.Null(CatalogRefusal.Find([entry], Dev("10.0.26100.1150"), Offer("1.16.65.3")));
    }

    [Fact]
    public void AMakersPackageOrAnAddon_DoesNotCount()
    {
        Assert.Null(CatalogRefusal.Find([Entry(source: "HP sp144427")], Dev("10.0.26100.1150"), Offer("1.16.65.3")));
        Assert.Null(CatalogRefusal.Find([Entry() with { Addon = "ext 1.0" }], Dev("10.0.26100.1150"), Offer("1.16.65.3")));
    }

    [Fact]
    public void TheVersionTheSourceListed_CountsWhenThePackageHasAnotherOne()
    {
        var entry = Entry() with { OfferedVersion = "1.16.70.0", Old = new HistoryDriver("1.16.1.0", null, "ASMedia", "oem1.inf") };
        Assert.NotNull(CatalogRefusal.Find([entry], Dev("1.16.1.0"), Offer("1.16.70.0")));
        Assert.Null(CatalogRefusal.Find([entry], Dev("1.16.1.0"), Offer("1.16.65.3")));
    }
}
