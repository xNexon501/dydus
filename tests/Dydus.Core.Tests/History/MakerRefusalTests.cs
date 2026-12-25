using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;

namespace Dydus.Core.Tests.History;

public class MakerRefusalTests
{
    private const string DeviceId = @"ACPI\INTC1025\0";
    private const string Installed = "1.10.0.0";
    private static readonly DateTimeOffset _now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private static DriverCandidate Candidate(string id = "sp144427", string source = "HP") => new()
    {
        Source = source,
        Id = id,
        Title = "Intel Trusted Execution Technology Driver",
        Version = DriverVersion.ParseOrNull("1.14.46.0")!.Value,
        Date = new DateOnly(2023, 3, 1),
        HardwareIds = [@"ACPI\INTC1025"],
    };

    private static Device Device(string? version) => new()
    {
        InstanceId = DeviceId,
        Driver = version is null ? null : new InstalledDriver { Provider = "Intel", Version = version },
    };

    private static HistoryEntry Entry(
        InstallResult result = InstallResult.KeptCurrent,
        string device = DeviceId,
        string source = "HP sp144427",
        string? old = Installed,
        string id = "20261204-120000-1") =>
        new(id, new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero), device, "Intel TXT", @"ACPI\INTC1025",
            new HistoryDriver(old, null, null, null), new HistoryDriver("1.14.46.0", null, null, null), null, source, result,
            "HP's package has no driver of its own (INF) for this device", null);

    [Fact]
    public void HistorySource_IsTheMakerAndThePackageId()
    {
        Assert.Equal("HP sp144427", MakerRefusal.HistorySource(Candidate()));
        Assert.Equal("Lenovo n32li04w", MakerRefusal.HistorySource(Candidate("n32li04w", "Lenovo")));
    }

    [Fact]
    public void KeptCurrentForTheSamePackageAndDriver_IsFound()
    {
        var entry = Entry();

        Assert.Same(entry, MakerRefusal.Find([entry], Device(Installed), Candidate(), _now));
    }

    /// <summary>Only an offer in the place of Windows' general driver can be older than what is installed: see <see cref="CatalogRefusal"/>.</summary>
    [Theory]
    [InlineData("HP", "1.14.46.0", true)]
    [InlineData("HP", "1.14.20.0", true)]
    [InlineData("HP", "1.15.0.0", false)]
    [InlineData("HP", "0.0.0.0", false)] // A package whose version is only known once it is unpacked.
    [InlineData("Dell", "1.14.20.0", false)]
    public void AnOlderPackageThanTheRefusedOne_OnAHigherInstalledNumber_IsFoundToo(string source, string version, bool found)
    {
        var older = Candidate("sp100000", source) with { Version = DriverVersion.ParseOrNull(version)!.Value };

        Assert.Equal(found, MakerRefusal.Find([Entry(old: "10.0.26100.1")], Device("10.0.26100.1"), older, _now) is not null);
        Assert.Null(MakerRefusal.Find([Entry()], Device(Installed), older, _now));
    }

    [Fact]
    public void InstanceIdCase_DoesNotMatter()
    {
        Assert.NotNull(MakerRefusal.Find([Entry(device: DeviceId.ToLowerInvariant())], Device(Installed), Candidate(), _now));
    }

    [Fact]
    public void TheNewestMatchingEntry_IsReturned()
    {
        var older = Entry(id: "a");
        var newer = Entry(id: "b");

        Assert.Same(newer, MakerRefusal.Find([older, newer], Device(Installed), Candidate(), _now));
    }

    [Theory]
    [InlineData(InstallResult.Failed)]
    [InlineData(InstallResult.Installed)]
    [InlineData(InstallResult.RebootRequired)]
    [InlineData(InstallResult.RolledBack)]
    public void OtherResults_AreNoRefusal(InstallResult result)
    {
        // A failure may be passing (network, disk); only "kept the current driver" says the package changes nothing.
        Assert.Null(MakerRefusal.Find([Entry(result)], Device(Installed), Candidate(), _now));
    }

    [Fact]
    public void ANewerReleaseOfThePackage_IsOfferedAgain()
    {
        Assert.Null(MakerRefusal.Find([Entry(source: "HP sp140000")], Device(Installed), Candidate(), _now));
    }

    [Fact]
    public void AnotherMakerWithTheSameId_IsNoRefusal()
    {
        Assert.Null(MakerRefusal.Find([Entry(source: "Dell sp144427")], Device(Installed), Candidate(), _now));
    }

    [Fact]
    public void ADifferentInstalledDriver_GetsTheOfferAgain()
    {
        // The device's driver changed since the attempt (rolled back, Windows Update, another source).
        Assert.Null(MakerRefusal.Find([Entry()], Device("1.12.0.0"), Candidate(), _now));
    }

    [Fact]
    public void AnotherDevice_IsNoRefusal()
    {
        Assert.Null(MakerRefusal.Find([Entry(device: @"ACPI\INTC1025\1")], Device(Installed), Candidate(), _now));
    }

    [Fact]
    public void ADeviceWithoutADriver_IsNotOfferedThePackageWithNothingForIt()
    {
        var entry = Entry(old: null);

        Assert.Same(entry, MakerRefusal.Find([entry], Device(null), Candidate(), _now));

        // It got a driver since, or it has one whose version is not known.
        Assert.Null(MakerRefusal.Find([entry], Device(Installed), Candidate(), _now));
        Assert.Null(MakerRefusal.Find([entry], Device(Installed) with { Driver = new InstalledDriver { Provider = "Intel" } }, Candidate(), _now));
    }

    /// <summary>A maker changed how its packages are built: the offer must not hide another source's driver at every check.</summary>
    [Fact]
    public void APackageThatFailedACheck_IsLeftOutForAWeek_InThisVersionOnly()
    {
        var entry = Entry(InstallResult.Failed) with { UnusableIn = ProductInfo.Version };

        Assert.Same(entry, MakerRefusal.Find([entry], Device(Installed), Candidate(), _now));
        Assert.Null(MakerRefusal.Find([entry], Device(Installed), Candidate(), entry.Time.AddDays(8)));
        Assert.Null(MakerRefusal.Find([entry], Device(Installed), Candidate("sp150000"), _now));
        Assert.Null(MakerRefusal.Find([entry with { UnusableIn = "0.1.0" }], Device(Installed), Candidate(), _now));
        Assert.NotNull(MakerRefusal.Find([entry with { Old = entry.Old with { Version = null } }], Device(null), Candidate(), _now));
    }
}
