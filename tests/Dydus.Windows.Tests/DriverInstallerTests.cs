using Dydus.Core.Drivers;
using Dydus.Core.Hardware;

namespace Dydus.Windows.Tests;

public class DriverInstallerTests
{
    [Fact]
    public void Pack_PutsTheMajorPartInTheHighWord() =>
        // 1.46.2024.221 as Windows stores it in SP_DRVINFO_DATA.DriverVersion.
        Assert.Equal(0x0001_002E_07E8_00DDUL, DriverInstaller.Pack(new DriverVersion(1, 46, 2024, 221)));

    /// <summary>0xE0000248: the device is forbidden by a policy. Windows has no text under that number, only under 0x800F0248.</summary>
    [Fact]
    public void Text_AnErrorOfWindowsDriverSetup_HasWordsAndItsOwnNumber()
    {
        int blocked = unchecked((int)0xE0000248);

        string text = DriverInstaller.Text(blocked);

        Assert.EndsWith(" (0xE0000248)", text, StringComparison.Ordinal);
        Assert.StartsWith(new System.ComponentModel.Win32Exception(unchecked((int)0x800F0248)).Message, text, StringComparison.Ordinal);
        Assert.DoesNotContain(new System.ComponentModel.Win32Exception(blocked).Message, text, StringComparison.Ordinal);
        Assert.EndsWith(" (0x00000005)", DriverInstaller.Text(5), StringComparison.Ordinal);
    }

    [Fact]
    public void Matching_TakesHardwareAndCompatibleIds_InAnyCase()
    {
        var byHardwareId = new Device { InstanceId = "A", HardwareIds = [@"PCI\VEN_8086&DEV_43E0"] };
        var byCompatibleId = new Device { InstanceId = "B", CompatibleIds = [@"pci\ven_8086&dev_43e0"] };
        var other = new Device { InstanceId = "C", HardwareIds = [@"PCI\VEN_8086&DEV_43E0&REV_11"] };

        Assert.Equal([byHardwareId, byCompatibleId], DriverInstaller.Matching([byHardwareId, byCompatibleId, other], @"PCI\VEN_8086&DEV_43E0"));
    }

    /// <summary>A rollback puts an add-on back on every device with its ID, but never onto a storage controller nobody picked.</summary>
    [Fact]
    public void StorageControllersWithout_OtherStorageDevicesThatLackThisInf()
    {
        const string Id = @"PCI\VEN_8086&DEV_43E0";
        var device = new Device { InstanceId = "A", HardwareIds = [Id], Driver = new InstalledDriver { Version = "1.0" }, ClassGuid = new Guid("4d36e97b-e325-11ce-bfc1-08002be10318") };
        Device[] present =
        [
            device,
            device with { InstanceId = "lacks it", ExtensionConfigurations = [$"oem5.inf:{Id},Install,01/01/2020,1.0.0.0"] },
            device with { InstanceId = "has it", ExtensionConfigurations = [$"OEM9.inf:{Id},Install,01/01/2020,1.0.0.0"] },
            device with { InstanceId = "no driver", Driver = null },
            device with { InstanceId = "another ID", HardwareIds = [@"PCI\X"] },
            device with { InstanceId = "not storage", ClassGuid = null },
        ];

        Assert.Equal(["lacks it"], DriverInstaller.StorageControllersWithout("oem9.inf", Id, device, present).Select(d => d.InstanceId));
    }

    [Theory]
    [InlineData(1, 5, 5, 2, 9, 9)] // a lower rank wins over date and version
    [InlineData(1, 6, 5, 1, 5, 9)] // then the newer date
    [InlineData(1, 5, 6, 1, 5, 5)] // then the higher version
    public void RankOrder_PutsTheDriverWindowsPrefersFirst(uint rank, ulong date, ulong version, uint rank2, ulong date2, ulong version2) =>
        Assert.True(DriverInstaller.RankOrder(rank, date, version).CompareTo(DriverInstaller.RankOrder(rank2, date2, version2)) < 0);
}
