using Dydus.Core.Background;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Engine.Tests;

public class BackgroundCheckTests
{
    private static DeviceResult Result(string id, UpdateStatus status, uint? problem = null, bool manualOnly = false)
    {
        var device = new Device { InstanceId = id, FriendlyName = "Device " + id, HardwareIds = ["PCI\\X"], ProblemCode = problem };
        var candidate = new DriverCandidate { Source = "Test", Id = "1", Title = "X", Version = new DriverVersion(2, 0, 0, 0), Date = new DateOnly(2026, 1, 1) };
        var offer = status == UpdateStatus.UpdateAvailable ? new DriverOffer(candidate, "PCI\\X", 0) : null;
        return new DeviceResult(device, new DeviceUpdateCheck(device, status, offer, manualOnly, []), null, NotChecked: false);
    }

    private static CheckRun Run(params DeviceResult[] results) => new(results, [], false, [], []);

    private static GpuCheck Card(string id, GpuUpdateState? state)
    {
        var gpu = GpuDevices.From(new Device
        {
            InstanceId = id,
            FriendlyName = "GPU " + id,
            ClassName = "Display",
            HardwareIds = ["PCI\\VEN_10DE&DEV_2786"],
            Driver = new InstalledDriver { Provider = "NVIDIA", Version = "32.0.15.6094", Date = new DateOnly(2024, 9, 1) },
        })!;
        var offer = state is null ? null : new GpuDriverOffer
        {
            Vendor = GpuVendor.Nvidia,
            Channel = GpuChannel.GameReady,
            Title = "GeForce Game Ready Driver",
            Version = "591.44",
            Date = new DateOnly(2026, 11, 1),
            DownloadUrl = new Uri("https://us.download.nvidia.com/x.exe"),
        };
        return new GpuCheck(gpu, GpuChannel.GameReady, offer, state, null, null);
    }

    [Fact]
    public void Drivers_RegularAndMissingDriverUpdates()
    {
        var found = BackgroundCheck.Drivers(
            Run(Result("A", UpdateStatus.UpdateAvailable), Result("B", UpdateStatus.UpdateAvailable, problem: 28), Result("C", UpdateStatus.UpToDate), Result("D", UpdateStatus.NotFound, problem: 28)),
            AppSettings.Default,
            NotificationText.English);

        Assert.Equal(
            [new FoundUpdate(FoundKind.Driver, "A", "Device A", "2.0.0.0"), new FoundUpdate(FoundKind.Driver, "B", "Device B", "2.0.0.0")],
            found);
    }

    [Fact]
    public void Drivers_StorageControllerOnlyWithTheStorageSwitch()
    {
        var run = Run(Result("S", UpdateStatus.UpdateAvailable, manualOnly: true));

        Assert.Empty(BackgroundCheck.Drivers(run, AppSettings.Default, NotificationText.English));
        Assert.Single(BackgroundCheck.Drivers(run, AppSettings.Default with { SelectStorageDrivers = true }, NotificationText.English));
    }

    [Fact]
    public void Drivers_NotWhatTheAppIgnores()
    {
        var settings = AppSettings.Default.Ignore(new IgnoredUpdate("A", "Device A", "2.0.0.0")).Ignore(new IgnoredUpdate("b", "Device B", null));

        var found = BackgroundCheck.Drivers(Run(Result("A", UpdateStatus.UpdateAvailable), Result("B", UpdateStatus.UpdateAvailable), Result("C", UpdateStatus.UpdateAvailable)), settings, NotificationText.English);

        Assert.Equal(["C"], found.Select(f => f.DeviceInstanceId));
    }

    [Fact]
    public void GraphicsCards_OnlyOffersTheTabWouldInstall()
    {
        var found = BackgroundCheck.GraphicsCards(
        [
            Card("G1", GpuUpdateState.UpdateAvailable),
            Card("G2", GpuUpdateState.NotInstalled),
            Card("G3", GpuUpdateState.UpToDate),
            Card("G4", GpuUpdateState.NotAnUpdateForThisCard),
            Card("G5", null),
        ], NotificationText.English);

        Assert.Equal(
            [new FoundUpdate(FoundKind.GraphicsCard, "G1", "GPU G1", "591.44"), new FoundUpdate(FoundKind.GraphicsCard, "G2", "GPU G2", "591.44")],
            found);
    }

    [Fact]
    public void Names_SayWhatADeviceWithoutADriverIs()
    {
        var device = new Device { InstanceId = "N", HardwareIds = ["PCI\\X"], ProblemCode = 28 };
        var candidate = new DriverCandidate { Source = "Test", Id = "1", Title = "Intel - Net - 24.40.0.4", Provider = "Intel Corporation", Version = new DriverVersion(24, 40, 0, 4), Date = new DateOnly(2026, 1, 1) };
        var result = new DeviceResult(device, new DeviceUpdateCheck(device, UpdateStatus.UpdateAvailable, new DriverOffer(candidate, "PCI\\X", 0), false, []), null, NotChecked: false);
        var card = Card("G", GpuUpdateState.NotInstalled);
        card = card with { Gpu = card.Gpu with { Device = card.Gpu.Device with { FriendlyName = "Microsoft Basic Display Adapter", Driver = new InstalledDriver { Provider = "Microsoft", Version = "10.0.26100.1", InfPath = "display.inf" } } } };

        Assert.Equal("Karta sieciowa (Intel)", Assert.Single(BackgroundCheck.Drivers(Run(result), AppSettings.Default, NotificationText.Polish)).DeviceName);
        Assert.Equal("NVIDIA graphics card", Assert.Single(BackgroundCheck.GraphicsCards([card], NotificationText.English)).DeviceName);
    }
}
