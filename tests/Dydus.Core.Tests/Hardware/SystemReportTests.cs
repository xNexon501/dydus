using System.Globalization;
using Dydus.Core.Hardware;

namespace Dydus.Core.Tests.Hardware;

public class SystemReportTests
{
    private static readonly MachineInfo _machine = new()
    {
        Cores = 6,
        LogicalProcessors = 12,
        InstalledMemoryBytes = 32UL * 1024 * 1024 * 1024,
        UsableMemoryBytes = 34_100_000_000,
        Firmware = FirmwareKind.Uefi,
        SecureBoot = true,
        IsLaptop = false,
    };

    [Fact]
    public void From_DevPc_PicksRealHardwareOnly()
    {
        var dump = FixtureDumps.Load(FixtureDumps.DevPc);

        var report = SystemReport.From(dump.System, _machine, dump.Devices);

        Assert.Equal("Windows 11 Pro", report.Windows);
        Assert.Equal("26H2", report.DisplayVersion);
        Assert.Equal("26300.9818", report.Build);
        Assert.Equal("Gigabyte Technology Co., Ltd. Z590 D", report.Motherboard);
        Assert.Equal(new DateOnly(2025, 6, 10), report.BiosDate);
        Assert.Equal(["11th Gen Intel(R) Core(TM) i5-11600K @ 3.90GHz"], report.Processors);
        Assert.Equal(["AMD Radeon RX 6800 XT", "Intel(R) UHD Graphics 750"], report.Graphics.Select(g => g.Name));
        Assert.Equal("32.0.21045.29003", report.Graphics[0].DriverVersion);
        Assert.Equal(["IR-SSDPR-S25A-240", "SSDPR-CX400-01T-G2", "WD Blue SN570 1TB"], report.Disks);

        // Hyper-V switch, Wi-Fi Direct, kernel debugger and Bluetooth PAN are software, not network cards.
        Assert.Equal(["Intel(R) Wi-Fi 6E AX210 160MHz", "Realtek Gaming GbE Family Controller"], report.Network);

        // AMD Streaming Audio (ROOT) and Bluetooth hands-free (BTHHFENUM) are not sound chips.
        Assert.Equal(["AMD High Definition Audio Device", "Realtek(R) Audio"], report.Sound);
    }

    [Theory]
    [InlineData("ROOT", false)]
    [InlineData("SWD", false)]
    [InlineData("BTHENUM", false)]
    [InlineData("BTHHFENUM", false)]
    [InlineData("{5D624F94-8850-40C3-A3FA-A4FD2080BAF3}", false)]
    [InlineData(null, false)]
    [InlineData("PCI", true)]
    [InlineData("USB", true)]
    [InlineData("HDAUDIO", true)]
    [InlineData("VMBUS", true)]
    public void IsHardware_ByEnumerator(string? enumerator, bool expected)
    {
        var device = new Device { InstanceId = "X\\Y\\Z", Enumerator = enumerator };

        Assert.Equal(expected, SystemReport.IsHardware(device));
    }

    [Theory]
    [InlineData("Core", "Home")]
    [InlineData("Professional", "Pro")]
    [InlineData("ProfessionalWorkstation", "Pro for Workstations")]
    [InlineData("EnterpriseSN", "Enterprise LTSC N")]
    [InlineData("ProfessionalWorkstationN", "Pro N for Workstations")]
    [InlineData("CloudEdition", "SE")]
    [InlineData("ServerRdsh", "Enterprise multi-session")]
    [InlineData("Enterprise", "Enterprise")]
    [InlineData("SomethingNew", "SomethingNew")]
    public void EditionName_LikeWindowsSettings(string id, string expected)
    {
        Assert.Equal(expected, SystemReport.EditionName(id));
    }

    [Theory]
    [InlineData("06/10/2025", 2025, 6, 10)]
    [InlineData("2025-06-10", null, null, null)]
    [InlineData("", null, null, null)]
    [InlineData(null, null, null, null)]
    public void ParseBiosDate_OnlySmbiosFormat(string? text, int? year, int? month, int? day)
    {
        DateOnly? expected = year is null ? null : new DateOnly(year.Value, month!.Value, day!.Value);

        Assert.Equal(expected, SystemReport.ParseBiosDate(text));
    }

    [Fact]
    public void FormatGigabytes_UsesBinaryGigabytesAndTheCulture()
    {
        Assert.Equal("32.0 GB", SystemReport.FormatGigabytes(32UL * 1024 * 1024 * 1024, CultureInfo.InvariantCulture));
        Assert.Equal("31,8 GB", SystemReport.FormatGigabytes(34_100_000_000, CultureInfo.GetCultureInfo("pl-PL")));
        Assert.Equal("31,8 ГБ", SystemReport.FormatGigabytes(34_100_000_000, CultureInfo.GetCultureInfo("ru-RU"), "ru"));
    }

    [Fact]
    public void ToText_EnglishLines()
    {
        var dump = FixtureDumps.Load(FixtureDumps.DevPc);

        var text = SystemReport.From(dump.System, _machine, dump.Devices).ToText();

        Assert.Contains("Windows: Windows 11 Pro 26H2, build 26300.9818, X64\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Firmware: UEFI, Secure Boot on\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Computer: Gigabyte Technology Co., Ltd. Z590 D (desktop)\r\n", text, StringComparison.Ordinal);
        Assert.Contains("BIOS: American Megatrends International, LLC. F11b (2025-06-10)\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Processor: 11th Gen Intel(R) Core(TM) i5-11600K @ 3.90GHz, 6 cores, 12 threads\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Memory: 32.0 GB installed, 31.8 GB usable\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Graphics: AMD Radeon RX 6800 XT (driver 32.0.21045.29003, ", text, StringComparison.Ordinal);
        Assert.Contains("Disk: WD Blue SN570 1TB\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Network: Realtek Gaming GbE Family Controller\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Sound: Realtek(R) Audio\r\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ToText_BiosDate_IsGregorianInAnyCulture()
    {
        var report = new SystemReport { Windows = "Windows 11", Build = "26100", Architecture = "X64", BiosVendor = "AMI", BiosDate = new DateOnly(2025, 6, 10) };
        var before = CultureInfo.CurrentCulture;
        try
        {
            // Thai uses the Buddhist calendar: 2025 is 2568 there.
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("th-TH");
            Assert.Contains("BIOS: AMI (2025-06-10)\r\n", report.ToText(), StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void ToText_LaptopUnknown_SaysNeither()
    {
        var report = new SystemReport { Windows = "Windows 11", Build = "26100", Architecture = "X64", Manufacturer = "Dell Inc.", Model = "XPS 13" };

        Assert.Contains("Computer: Dell Inc. XPS 13\r\n", report.ToText(), StringComparison.Ordinal);
        Assert.Contains("Computer: Dell Inc. XPS 13 (laptop)\r\n", (report with { IsLaptop = true }).ToText(), StringComparison.Ordinal);
    }

    [Fact]
    public void ToText_LeavesOutWhatIsUnknown()
    {
        var system = new SystemInfo { OsVersion = "10.0.19045", OsBuild = 19045, Architecture = "X64" };

        var text = new SystemReport
        {
            Windows = "Windows 10",
            Build = "19045",
            Architecture = "X64",
        }.ToText();
        var built = SystemReport.From(system, new MachineInfo { Firmware = FirmwareKind.LegacyBios, SecureBoot = false }, []);

        Assert.Equal("Windows: Windows 10, build 19045, X64\r\n", text);
        Assert.Null(built.SecureBoot);
        Assert.Contains("Firmware: Legacy BIOS\r\n", built.ToText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Memory", built.ToText(), StringComparison.Ordinal);
    }
}
