using Dydus.Core.Gpu;
using Dydus.Core.Hardware;

namespace Dydus.Core.Tests.Gpu;

public class GpuDevicesTests
{
    [Fact]
    public void Dev_pc_has_the_radeon_and_the_intel_igpu_but_not_their_audio_functions()
    {
        var gpus = GpuDevices.Find(FixtureDumps.Load(FixtureDumps.DevPc).Devices);

        Assert.Equal(
            [(GpuVendor.Amd, (ushort)0x73BF), (GpuVendor.Intel, (ushort)0x4C8A)],
            gpus.Select(g => (g.Vendor, g.Id.DeviceId)).OrderBy(g => g.Vendor));
        Assert.All(gpus, g => Assert.Equal("Display", g.Device.ClassName));
    }

    [Fact]
    public void Is_gpu_is_true_for_the_display_adapters_only()
    {
        var dump = FixtureDumps.Load(FixtureDumps.DevPc);

        Assert.True(GpuDevices.IsGpu(FixtureDumps.DeviceWithHardwareId(dump, @"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C1")));
        Assert.False(GpuDevices.IsGpu(FixtureDumps.DeviceWithHardwareId(dump, @"PCI\VEN_1002&DEV_AB28&SUBSYS_AB281002&REV_00")));
        Assert.Equal(2, dump.Devices.Count(GpuDevices.IsGpu));
    }

    [Fact]
    public void Hyper_v_vm_has_no_vendor_gpu()
    {
        Assert.Empty(GpuDevices.Find(FixtureDumps.Load(FixtureDumps.HyperVVm).Devices));
    }

    [Fact]
    public void A_display_adapter_of_another_vendor_is_left_out()
    {
        var other = new Device
        {
            InstanceId = @"PCI\VEN_1234&DEV_1111&SUBSYS_00000000&REV_02\3&1",
            ClassName = "Display",
            HardwareIds = [@"PCI\VEN_1234&DEV_1111&SUBSYS_00000000&REV_02"],
        };

        Assert.Empty(GpuDevices.Find([other]));
    }

    private static GpuDevice Card(string hardwareId, int slot) =>
        GpuDevices.From(new Device { InstanceId = $@"{hardwareId}\{slot}", ClassName = "Display", HardwareIds = [hardwareId] })!;

    [Theory]
    [InlineData(@"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C1", true)] // the same board
    [InlineData(@"PCI\VEN_1002&DEV_73BF&SUBSYS_0E3A1002&REV_C1", true)] // another brand's
    [InlineData(@"PCI\VEN_1002&DEV_73BF", true)] // revision not known
    [InlineData(@"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C3", false)] // RX 6800 next to an RX 6800 XT
    [InlineData(@"PCI\VEN_1002&DEV_744C&SUBSYS_52011849&REV_C1", false)]
    [InlineData(@"PCI\VEN_10DE&DEV_73BF&SUBSYS_52011849&REV_C1", false)]
    public void Twins_are_two_cards_of_one_model(string other, bool twins)
    {
        var card = Card(@"PCI\VEN_1002&DEV_73BF&SUBSYS_52011849&REV_C1", 1);

        Assert.Equal(twins, GpuDevices.AreTwins(card, Card(other, 2)));
        Assert.Equal(twins, GpuDevices.AreTwins(Card(other, 2), card));
        Assert.False(GpuDevices.AreTwins(card, card));
    }
}
