using Dydus.Core.Hardware;
using Dydus.Sources.MicrosoftCatalog;

namespace Dydus.Sources.Tests.MicrosoftCatalog;

public class CatalogQueriesTests
{
    private const string Nic = @"PCI\VEN_10EC&DEV_2600";

    private static readonly string[] _nicHardware = [$"{Nic}&SUBSYS_159C1025&REV_21", $"{Nic}&SUBSYS_159C1025", $"{Nic}&CC_020000", $"{Nic}&CC_0200"];
    private static readonly string[] _nicCompatible = [$"{Nic}&REV_21", Nic, @"PCI\VEN_10EC&CC_020000", @"PCI\VEN_10EC&CC_0200", @"PCI\VEN_10EC", @"PCI\CC_0200"];

    private static Device Dev(string? inf, string? match, string[] hardware, string[]? compatible = null) => new()
    {
        InstanceId = "1",
        HardwareIds = hardware,
        CompatibleIds = compatible ?? [],
        Driver = inf is null ? null : new InstalledDriver { Version = "1.0", InfPath = inf, MatchingDeviceId = match },
    };

    [Fact]
    public void MakersDriver_EveryIdDownToTheInstalledMatch_WithoutRepeats()
    {
        // The general ID is a compatible ID here; the ones with REV and the longer class code only repeat others.
        Assert.Equal(
            [$"{Nic}&SUBSYS_159C1025", $"{Nic}&CC_0200", Nic],
            CatalogQueries.IdsFor(Dev("oem5.inf", Nic, _nicHardware, _nicCompatible)));
    }

    [Fact]
    public void MakersDriver_NothingLessSpecificThanTheInstalledMatch()
    {
        Assert.Equal([$"{Nic}&SUBSYS_159C1025"], CatalogQueries.IdsFor(Dev("oem5.inf", $"{Nic}&SUBSYS_159C1025", _nicHardware, _nicCompatible)));

        // Matched on an ID with REV: the shorter one would be a less specific match.
        Assert.Equal(
            [@"USB\VID_8087&PID_0026&REV_0002"],
            CatalogQueries.IdsFor(Dev("oem5.inf", @"USB\VID_8087&PID_0026&REV_0002", [@"USB\VID_8087&PID_0026&REV_0002", @"USB\VID_8087&PID_0026"])));
    }

    [Fact]
    public void WindowsDriver_OnlyIdsThatNameTheDevice()
    {
        Assert.Equal(
            [$"{Nic}&SUBSYS_159C1025", Nic],
            CatalogQueries.IdsFor(Dev("rt640x64.inf", @"PCI\CC_0200", _nicHardware, _nicCompatible)));
        Assert.Empty(CatalogQueries.IdsFor(Dev("machine.inf", "*PNP0C02", [@"ACPI\VEN_PNP&DEV_0C02", @"ACPI\PNP0C02", "*PNP0C02"])));
        Assert.Empty(CatalogQueries.IdsFor(Dev("usbhub3.inf", @"USB\ROOT_HUB30", [@"USB\ROOT_HUB30"])));
    }

    [Theory]
    [InlineData("keyboard.inf", @"HID\VID_046D&PID_C52B&MI_00")]
    [InlineData("monitor.inf", @"MONITOR\GBT2724")]
    public void WindowsDriver_KeyboardsMiceAndMonitors_AreNotAskedAbout(string inf, string id)
    {
        Assert.Empty(CatalogQueries.IdsFor(Dev(inf, null, [id])));
        Assert.Equal([id], CatalogQueries.IdsFor(Dev("oem5.inf", id, [id])));
    }

    [Fact]
    public void NoDriver_HardwareIdsAndTheCompatibleOnesThatNameTheDevice() =>
        Assert.Equal(
            [$"{Nic}&SUBSYS_159C1025", $"{Nic}&CC_0200", Nic],
            CatalogQueries.IdsFor(Dev(null, null, _nicHardware, _nicCompatible)));

    [Fact]
    public void AcpiIds_WithoutTheStarForm() =>
        Assert.Equal(
            [@"ACPI\VEN_INTC&DEV_1041", @"ACPI\INTC1041"],
            CatalogQueries.IdsFor(Dev(null, null, [@"ACPI\VEN_INTC&DEV_1041", @"ACPI\INTC1041", "*INTC1041"])));

    [Fact]
    public void IdsWithBraces_AreNeverSearched() =>
        Assert.Equal(
            [@"BTHENUM\Plain"],
            CatalogQueries.IdsFor(Dev(null, null, [@"BTHENUM\{0000111e-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&2024", @"BTHENUM\Plain"])));

    [Fact]
    public void ManyIds_AreCappedAndKeepTheInstalledMatch()
    {
        string[] ids = [.. Enumerable.Range(0, 20).Select(i => $@"SWC\VEN_10EC&AID_{i:D4}")];

        var asked = CatalogQueries.IdsFor(Dev("oem5.inf", ids[^1], ids));

        Assert.Equal(CatalogQueries.MaxPerDevice, asked.Count);
        Assert.Equal(ids[0], asked[0]);
        Assert.Equal(ids[^1], asked[^1]);
    }

    [Fact]
    public void Order_ProblemsThenPriorityClassesThenOtherMakersThenWindows()
    {
        var devPc = Fixtures.DevPcDevices();
        var withProblem = devPc.First(d => d.Driver?.InfPath?.StartsWith("oem", StringComparison.OrdinalIgnoreCase) == true) with { ProblemCode = 10 };

        var order = CatalogQueries.Order([.. devPc, withProblem]);

        int Tier(Device d) => d.Driver is null || d.ProblemCode is > 0 ? 0
            : !d.Driver.InfPath!.StartsWith("oem", StringComparison.OrdinalIgnoreCase) ? 3
            : d.ClassName is "Net" or "Display" or "MEDIA" or "Bluetooth" ? 1 : 2;
        Assert.Contains(withProblem, order);
        Assert.Equal([0, 1, 2, 3], order.Select(Tier).Distinct().Order());
        Assert.Equal(order.Select(Tier).Order(), order.Select(Tier));
        Assert.All(order, d => Assert.NotEmpty(CatalogQueries.IdsFor(d)));
    }

    [Fact]
    public void Order_LeavesOutDevicesWithNothingToSearchFor()
    {
        const string Service = @"BTHENUM\{74ec2172-0bad-4d01-8f77-997b2be0722a}";
        var headphones = Dev(null, null, [Service + "_VID&0001004c_PID&2024", Service]);
        var network = Dev(null, null, [@"PCI\VEN_8086&DEV_2725"]) with { InstanceId = "2", ProblemCode = 28 };

        Assert.Equal([network], CatalogQueries.Order([headphones, network]));
    }

    /// <summary>For the user's browser: the ID must arrive there whole.</summary>
    [Fact]
    public void SearchPage_IsTheCatalogsOwnPage() => Assert.Equal(
        "https://www.catalog.update.microsoft.com/Search.aspx?q=VEN_8086%26DEV_51CB&scol=DateComputed&sdir=desc",
        MicrosoftUpdateCatalogSource.SearchPage("VEN_8086&DEV_51CB").AbsoluteUri);
}
