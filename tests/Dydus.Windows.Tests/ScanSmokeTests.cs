namespace Dydus.Windows.Tests;

/// <summary>
/// Runs a real, read-only scan on whatever machine runs the tests (dev PC or CI runner).
/// Catches interop mistakes (struct sizes, buffer handling) that unit tests can't see.
/// </summary>
public class ScanSmokeTests
{
    [Fact]
    public void Scan_FindsDevicesWithUniqueInstanceIds()
    {
        var devices = DeviceScanner.Scan();

        Assert.NotEmpty(devices);
        Assert.All(devices, d => Assert.False(string.IsNullOrWhiteSpace(d.InstanceId)));
        Assert.Equal(devices.Count, devices.Select(d => d.InstanceId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Scan_ReadsClassesStatusAndDrivers()
    {
        var devices = DeviceScanner.Scan();

        // Every Windows machine has at least a computer node and some devices with drivers and hardware IDs.
        Assert.Contains(devices, d => d.ClassName == "Computer");
        Assert.Contains(devices, d => d.HardwareIds.Count > 0);
        Assert.Contains(devices, d => d.Driver is { Version: not null, InfPath: not null, Date: not null });
        Assert.Contains(devices, d => d.ClassDescription is not null);
        Assert.All(devices, d => Assert.NotNull(d.StatusFlags));
    }

    /// <summary>
    /// Windows answers "not found" for a property a device does not have. If it said something else, every device without a
    /// driver would count as one with an unknown driver, and the cleanup would keep its packages for good.
    /// </summary>
    [Fact]
    public void Scan_NoDriver_IsNotTheSameAsAnUnreadOne()
    {
        var (present, notPresent) = DeviceScanner.ScanWithNotPresent();

        Assert.DoesNotContain(present.Concat(notPresent), d => d.DriverUnread);
    }

    [Fact]
    public void SystemInfo_ReportsWindowsBuild()
    {
        var system = SystemInfoReader.Read();

        Assert.True(system.OsBuild >= 10240, $"Unexpected build {system.OsBuild}");
        Assert.StartsWith("10.0.", system.OsVersion, StringComparison.Ordinal);
        Assert.False(string.IsNullOrEmpty(system.Architecture));
    }

    [Fact]
    public void MachineInfo_ReportsProcessorsAndMemory()
    {
        var machine = MachineInfoReader.Read();

        // Threads are counted from the processor groups' masks; the CPU count .NET sees can only be lower (affinity).
        Assert.NotNull(machine.Cores);
        Assert.InRange(machine.LogicalProcessors!.Value, Math.Max(machine.Cores.Value, Environment.ProcessorCount), 4096);
        Assert.True(machine.UsableMemoryBytes > 256UL * 1024 * 1024);

        // Installed RAM is missing only on machines with broken SMBIOS tables; when present it is at least the usable RAM.
        Assert.True(machine.InstalledMemoryBytes is null || machine.InstalledMemoryBytes >= machine.UsableMemoryBytes);
    }

    [Fact]
    public void OnlyTheRestorePointListUsesWmi()
    {
        // Hard rule: hardware data comes from SetupAPI/CfgMgr32, never WMI. The one allowed WMI use is listing
        // System Restore points (no other documented way exists), kept in a single source file.
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Dydus.slnx")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var users = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(f => File.ReadAllText(f) is var text
                && (text.Contains("System.Management", StringComparison.Ordinal)
                    || text.Contains("Microsoft.Management.Infrastructure", StringComparison.Ordinal)))
            .Select(f => Path.GetRelativePath(root.FullName, f).Replace('\\', '/'))
            .ToList();

        Assert.Equal(["src/Dydus.Windows/RestorePoint.cs"], users);
    }
}
