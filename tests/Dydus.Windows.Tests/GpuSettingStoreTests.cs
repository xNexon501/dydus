using Dydus.Core.Gpu;
using Microsoft.Win32;

namespace Dydus.Windows.Tests;

public class GpuSettingStoreTests
{
    private static readonly GpuSettingValue _binary = new("ConservationIdleTime", true, 0);
    private static readonly GpuSettingValue _number = new("OverlayTestMode", false, 5);

    [Fact]
    public void Decode_ReadsTheTwoForms()
    {
        Assert.Equal(10u, GpuSettingStore.Decode(_binary, new byte[] { 10, 0, 0, 0 }, RegistryValueKind.Binary));
        Assert.Equal(5u, GpuSettingStore.Decode(_number, 5, RegistryValueKind.DWord));
        Assert.Equal(uint.MaxValue, GpuSettingStore.Decode(_number, -1, RegistryValueKind.DWord));
        Assert.Null(GpuSettingStore.Decode(_number, null, null));
    }

    [Fact]
    public void Decode_AnotherForm_IsRefused_SoItIsNeverOverwritten()
    {
        Assert.Throws<InvalidDataException>(() => GpuSettingStore.Decode(_binary, 10, RegistryValueKind.DWord));
        Assert.Throws<InvalidDataException>(() => GpuSettingStore.Decode(_binary, new byte[] { 10 }, RegistryValueKind.Binary));
        Assert.Throws<InvalidDataException>(() => GpuSettingStore.Decode(_number, "5", RegistryValueKind.String));
    }

    [Theory]
    [InlineData(0, "1", true)]
    [InlineData(0, "0", false)]
    [InlineData(1, "NVAPI Error: NVAPI_NVIDIA_DEVICE_NOT_FOUND", null)]
    [InlineData(0, "", null)]
    [InlineData(1, "0", null)]
    public void Ansel_OnlyAClearAnswerCounts(int code, string output, bool? on) => Assert.Equal(on, AnselTool.ParseState(code, output));
}
