using System.Text;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Engine.Tests;

public class DriverReportTests
{
    private static readonly DateTimeOffset _created = new(2026, 12, 11, 14, 30, 0, TimeSpan.FromHours(1));

    private static Device Device(string name, string instanceId, string className = "Net", string? hardwareId = null, uint? problem = null) => new()
    {
        InstanceId = instanceId,
        FriendlyName = name,
        Manufacturer = "Contoso",
        ClassName = className,
        ClassDescription = className == "Net" ? "Network adapters" : className,
        HardwareIds = [hardwareId ?? "PCI\\VEN_8086&DEV_15F3"],
        ProblemCode = problem,
        StatusFlags = 0,
        Driver = new InstalledDriver { Version = "1.0.0.0", Date = new DateOnly(2024, 5, 1), Provider = "Contoso", InfPath = "oem12.inf" },
    };

    private static DeviceResult Result(Device device, UpdateStatus status, bool manualOnly = false, string? error = null, bool notChecked = false)
    {
        if (error is not null)
        {
            return new DeviceResult(device, null, error, notChecked);
        }

        var candidate = new DriverCandidate
        {
            Source = "Windows Update",
            Id = "1",
            Title = "Contoso driver",
            Version = new DriverVersion(2, 0, 0, 0),
            Date = new DateOnly(2026, 1, 2),
        };
        var offer = status == UpdateStatus.UpdateAvailable ? new DriverOffer(candidate, device.HardwareIds[0], 0) : null;
        return new DeviceResult(device, new DeviceUpdateCheck(device, status, offer, manualOnly, []), null, notChecked);
    }

    private static CheckRun Run(params DeviceResult[] results) => new(results, [], false, [], []);

    [Fact]
    public void Rows_EveryDeviceInReportOrder()
    {
        var gpu = Device("Radeon RX 7800 XT", "PCI\\GPU\\1", "Display");
        var hdmi = Device("AMD High Definition Audio Device", "HDAUDIO\\HDMI\\1", "MEDIA");
        var run = new CheckRun(
            [
                Result(Device("Zeta adapter", "PCI\\Z\\1"), UpdateStatus.UpToDate),
                Result(Device("Failing", "PCI\\F\\1"), UpdateStatus.NotFound, error: "catalog timed out"),
                Result(Device("Alpha adapter", "PCI\\A\\1"), UpdateStatus.UpToDate),
                Result(Device("Ignored one", "PCI\\I\\1"), UpdateStatus.UpdateAvailable),
                Result(Device("Wi-Fi", "PCI\\W\\1"), UpdateStatus.UpdateAvailable),
                Result(Device("Later", "PCI\\L\\1"), UpdateStatus.NotFound, notChecked: true),
                Result(Device("Nothing", "PCI\\N\\1"), UpdateStatus.NotFound),
            ],
            [],
            false,
            [new GpuDevice(gpu, new PciDeviceId(0x1002, 0x747E, null, null, null))],
            [hdmi]);
        var settings = AppSettings.Default.Ignore(new IgnoredUpdate("PCI\\I\\1", "Ignored one", null));

        var rows = DriverReport.Rows(run, settings);

        Assert.Equal(
            ["Wi-Fi", "Ignored one", "Failing", "Later", "Nothing", "Alpha adapter", "Zeta adapter", "Radeon RX 7800 XT", "AMD High Definition Audio Device"],
            rows.Select(r => r.Device));
        Assert.Equal(
            [ReportGroup.UpdateAvailable, ReportGroup.Ignored, ReportGroup.CheckFailed, ReportGroup.NotChecked, ReportGroup.NoUpdateFound,
                ReportGroup.UpToDate, ReportGroup.UpToDate, ReportGroup.GraphicsCard, ReportGroup.GraphicsPackagePart],
            rows.Select(r => r.Group));

        var update = rows[0];
        Assert.Equal("2.0.0.0", update.AvailableVersion);
        Assert.Equal(new DateOnly(2026, 1, 2), update.AvailableDate);
        Assert.Equal("Windows Update", update.Source);
        Assert.Equal("1.0.0.0", update.InstalledVersion);
        Assert.Equal("oem12.inf", update.Inf);
        Assert.Equal("Network adapters", update.Class);
        Assert.Equal("2.0.0.0", rows[1].AvailableVersion);
        Assert.Equal("catalog timed out", rows[2].Note);
        Assert.Null(rows[5].AvailableVersion);
    }

    [Fact]
    public void Rows_StorageControllerUpdate_SaysItIsPickedByHand()
    {
        var rows = DriverReport.Rows(Run(Result(Device("NVMe", "PCI\\S\\1", "SCSIAdapter"), UpdateStatus.UpdateAvailable, manualOnly: true)), AppSettings.Default);

        Assert.Contains("picked by hand", rows[0].Note, StringComparison.Ordinal);
    }

    [Fact]
    public void Rows_MasksMacAddressesInHardwareIds_AndKeepsProblems()
    {
        var device = Device("Headphones", "BTHENUM\\X\\1", "Bluetooth", hardwareId: "BTHENUM\\Dev_A1B2C3D4E5F6", problem: 28);

        var row = DriverReport.Rows(Run(Result(device, UpdateStatus.NotFound)), AppSettings.Default)[0];

        Assert.Equal("BTHENUM\\Dev_XXXXXXXXXXXX", row.HardwareId);
        Assert.Equal("Bluetooth (name not shown)", row.Device);
        Assert.StartsWith("Code 28", row.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void Rows_KeepsHardwareNames()
    {
        var device = Device("Intel(R) Wireless Bluetooth(R)", "USB\\VID_8087&PID_0032\\5&1", "Bluetooth");

        var row = DriverReport.Rows(Run(Result(device, UpdateStatus.UpToDate)), AppSettings.Default)[0];

        Assert.Equal("Intel(R) Wireless Bluetooth(R)", row.Device);
    }

    [Fact]
    public void Rows_KeepsSoftwareComponentNames()
    {
        var device = Device("Realtek Audio Effects Component", "SWD\\DRIVERENUM\\X&1", "SoftwareComponent", hardwareId: "SWC\\VEN_10EC&AID_0001");

        var row = DriverReport.Rows(Run(Result(device, UpdateStatus.UpdateAvailable)), AppSettings.Default)[0];

        Assert.Equal("Realtek Audio Effects Component", row.Device);
    }

    [Fact]
    public void Rows_HidesNamesOfSoftwareDevices()
    {
        var device = Device("Headphones (Anna's AirPods)", "SWD\\MMDEVAPI\\{0.0.0.00000000}", "AudioEndpoint", hardwareId: "SWD\\MMDEVAPI\\AudioEndpoint");

        var row = DriverReport.Rows(Run(Result(device, UpdateStatus.NotFound)), AppSettings.Default)[0];

        Assert.Equal("AudioEndpoint (name not shown)", row.Device);
    }

    [Fact]
    public void Text_HasSectionsAndNoInstanceIds()
    {
        var run = Run(
            Result(Device("Wi-Fi", "PCI\\VEN_8086&DEV_15F3\\SERIAL123"), UpdateStatus.UpdateAvailable),
            Result(Device("Disk", "SCSI\\DISK\\SERIAL456", "DiskDrive"), UpdateStatus.UpToDate));

        string text = Decode(DriverReport.Create(ReportFormat.Text, run, AppSettings.Default, null, _created, ";"));

        Assert.StartsWith("DYDUŚ driver report\r\nCreated: 2026-12-11 14:30 (UTC+01:00)", text, StringComparison.Ordinal);
        Assert.Contains("2 devices checked: 1 update available, 0 ignored, 1 up to date", text, StringComparison.Ordinal);
        Assert.Contains("Update available (1)\r\n====================\r\n\r\nWi-Fi\r\n", text, StringComparison.Ordinal);
        Assert.Contains("  Installed: 1.0.0.0 (2024-05-01), Contoso, oem12.inf\r\n  Available: 2.0.0.0 (2026-01-02), Windows Update\r\n", text, StringComparison.Ordinal);
        Assert.Contains("Up to date (1)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SERIAL", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Notes", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Text_DeviceWithoutDriver_SaysSo()
    {
        var device = Device("Unknown thing", "PCI\\U\\1") with { Driver = null };

        string text = Decode(DriverReport.Create(ReportFormat.Text, Run(Result(device, UpdateStatus.NotFound)), AppSettings.Default, null, _created, ","));

        Assert.Contains("  Installed: no driver\r\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Csv_HasBomHeaderAndSeparator()
    {
        var run = Run(Result(Device("Wi-Fi; \"6E\"", "PCI\\W\\SERIAL"), UpdateStatus.UpdateAvailable));

        byte[] bytes = DriverReport.Create(ReportFormat.Csv, run, AppSettings.Default, null, _created, ";");

        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
        string[] lines = Decode(bytes).Split("\r\n");
        Assert.StartsWith("Status;Class;Device;Manufacturer;Installed version;", lines[0], StringComparison.Ordinal);
        Assert.Equal(
            "Update available;Network adapters;\"Wi-Fi; \"\"6E\"\"\";Contoso;1.0.0.0;2024-05-01;Contoso;oem12.inf;2.0.0.0;2026-01-02;Windows Update;PCI\\VEN_8086&DEV_15F3;;",
            lines[1]);
        Assert.Equal("", lines[2]);
        Assert.DoesNotContain("SERIAL", Decode(bytes), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("plain", "plain")]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("two\nlines", "\"two\nlines\"")]
    [InlineData("=HYPERLINK(\"x\")", "\"'=HYPERLINK(\"\"x\"\")\"")]
    [InlineData("+1", "'+1")]
    [InlineData("-cmd", "'-cmd")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("a;b", "a;b")]
    public void CsvCell_QuotesAndDefusesFormulas(string? value, string expected) =>
        Assert.Equal(expected, DriverReport.CsvCell(value, ","));

    [Theory]
    [InlineData("C:\\x\\report.csv", ReportFormat.Csv)]
    [InlineData("report.CSV", ReportFormat.Csv)]
    [InlineData("report.txt", ReportFormat.Text)]
    [InlineData("report", ReportFormat.Text)]
    public void FormatFor_ByExtension(string path, ReportFormat expected) =>
        Assert.Equal(expected, DriverReport.FormatFor(path));

    [Fact]
    public void DefaultFileName_HasDateAndExtension()
    {
        Assert.Equal("dydus-report-20261211-1430.txt", DriverReport.DefaultFileName(_created, ReportFormat.Text));
        Assert.Equal("dydus-report-20261211-1430.csv", DriverReport.DefaultFileName(_created, ReportFormat.Csv));
    }

    private static string Decode(byte[] bytes) => new UTF8Encoding(false).GetString(bytes.AsSpan(3));
}
