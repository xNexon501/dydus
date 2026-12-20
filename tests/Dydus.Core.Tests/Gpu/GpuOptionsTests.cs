using Dydus.Core.Gpu;
using Dydus.Core.History;
using Dydus.Core.Settings;

namespace Dydus.Core.Tests.Gpu;

public class GpuOptionsTests
{
    [Fact]
    public void NothingIsChosenByDefault()
    {
        Assert.Empty(AppSettings.Default.OptionsFor(GpuVendor.Nvidia));
        Assert.Empty(AppSettings.Default.OptionsFor(GpuVendor.Amd));
        Assert.Equal(["-s", "-n", "Display.Driver", "HDAudio.Driver"], GpuInstaller.Arguments(GpuVendor.Nvidia));
    }

    [Fact]
    public void PhysX_GoesInNextToBothDrivers()
    {
        Assert.Equal(["-s", "-n", "Display.Driver", "HDAudio.Driver", "Display.PhysX"], GpuInstaller.Arguments(GpuVendor.Nvidia, [GpuOption.AnselOff, GpuOption.PhysX]));
        Assert.Equal(["-s", "-n", "Display.Driver", "HDAudio.Driver"], GpuInstaller.Arguments(GpuVendor.Nvidia, [GpuOption.AnselOff]));
    }

    [Fact]
    public void Chosen_OnlyTheVendorsOwn_InTheShownOrder() =>
        Assert.Equal(
            [GpuOption.AudioSleepOff, GpuOption.CrashDefenderOff],
            GpuOptions.Chosen(GpuVendor.Amd, [GpuOption.CrashDefenderOff, GpuOption.PhysX, GpuOption.AudioSleepOff, GpuOption.AudioSleepOff]));

    [Fact]
    public void Intel_HasNone() => Assert.Empty(GpuOptions.For(GpuVendor.Intel));

    [Fact]
    public void EveryOption_IsDoneInOneWay()
    {
        foreach (var option in Enum.GetValues<GpuOption>())
        {
            int ways = (option == GpuOption.PhysX ? 1 : 0) + (GpuSetting.Of(option) is null ? 0 : 1) + (AmdPart.Of(option) is null ? 0 : 1);
            Assert.Equal((option, 1), (option, ways));
            Assert.NotEqual(option.ToString(), option == GpuOption.PhysX ? "" : GpuOptions.Name(option));
        }
    }

    [Fact]
    public void Ticks_AreKeptPerVendor_AndSurviveTheFile()
    {
        var settings = AppSettings.Default
            .WithOption(GpuVendor.Nvidia, GpuOption.PhysX, chosen: true)
            .WithOption(GpuVendor.Amd, GpuOption.AudioSleepOff, chosen: true);

        var read = AppSettings.Deserialize(settings.Serialize());

        Assert.Equal([GpuOption.PhysX], read.OptionsFor(GpuVendor.Nvidia));
        Assert.Equal([GpuOption.AudioSleepOff], read.OptionsFor(GpuVendor.Amd));
        Assert.Empty(read.WithOption(GpuVendor.Nvidia, GpuOption.PhysX, chosen: false).OptionsFor(GpuVendor.Nvidia));
        Assert.Empty(read.OptionsFor(GpuVendor.Intel));
    }

    [Fact]
    public void Overlays_AreOneTickForBothVendors()
    {
        // WHY: the value is one for the whole PC, so an update of the other card would take it back.
        var on = AppSettings.Default.WithOption(GpuVendor.Nvidia, GpuOption.OverlaysOff, chosen: true);
        Assert.Equal([GpuOption.OverlaysOff], on.OptionsFor(GpuVendor.Amd));

        var off = on.WithOption(GpuVendor.Amd, GpuOption.OverlaysOff, chosen: false);
        Assert.Empty(off.OptionsFor(GpuVendor.Nvidia));
    }

    [Fact]
    public void Untick_EverywhereItIsTicked()
    {
        var settings = AppSettings.Default
            .WithOption(GpuVendor.Nvidia, GpuOption.AudioSleepOff, chosen: true)
            .WithOption(GpuVendor.Amd, GpuOption.AudioSleepOff, chosen: true)
            .WithOption(GpuVendor.Amd, GpuOption.CrashDefenderOff, chosen: true);

        var next = settings.WithoutOption(GpuOption.AudioSleepOff);

        Assert.Empty(next.OptionsFor(GpuVendor.Nvidia));
        Assert.Equal([GpuOption.CrashDefenderOff], next.OptionsFor(GpuVendor.Amd));
    }

    [Fact]
    public void SettingsFile_WithoutOptions_IsRead_WithAnUnknownOne_IsNot()
    {
        string json = AppSettings.Default.Serialize();
        Assert.DoesNotContain("Options", json, StringComparison.Ordinal);
        Assert.Empty(AppSettings.Deserialize(json).OptionsFor(GpuVendor.Amd));

        string odd = AppSettings.Default.WithOption(GpuVendor.Amd, GpuOption.CrashDefenderOff, true).Serialize().Replace("\"CrashDefenderOff\"", "77", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => AppSettings.Deserialize(odd));
    }

    [Theory]
    [InlineData(GpuOption.CrashDefenderOff, @"Packages\Drivers\Display\WT6A_INF\amdfendr\amdfendr.inf")]
    [InlineData(GpuOption.ControllerEmulationOff, @"Packages\Drivers\Display\WT6A_INF\amdxe\amdxe.inf")]
    [InlineData(GpuOption.NoiseSuppressionOff, null)]
    public void AmdPart_IsFoundInItsOwnFolder(GpuOption option, string? expected)
    {
        string[] files =
        [
            @"Packages\Drivers\Display\WT6A_INF\u0206915.inf",
            @"Packages\Drivers\Display\WT6A_INF\amdfendr\amdfendr.inf",
            @"Packages\Drivers\Display\WT6A_INF\amdxe\amdxe.inf",

            // Not in a folder of its own: taking that folder away would take the driver too.
            @"Packages\Drivers\Display\WT6A_INF\amdfdans.inf",
        ];

        Assert.Equal(expected, AmdPart.Of(option)!.FindInf(files));
    }

    [Fact]
    public void HistoryEntry_OfAnOption_SurvivesTheFile_AndIsNoDriver()
    {
        var none = new HistoryDriver(null, null, null, null);
        var entry = new HistoryEntry("1", DateTimeOffset.UnixEpoch, "PCI\\X", "Card", "PCI\\X", none, none, null, "s", InstallResult.Installed, null, null,
            Option: new HistoryOption("OverlaysOff", [new HistoryValue("OverlayTestMode", null, 5)]));

        string json = InstallHistory.Empty.Add(entry).Serialize();
        var read = InstallHistory.Deserialize(json).Entries[0];

        Assert.False(read.IsDriver);
        Assert.True((entry with { Option = null }).IsDriver);
        Assert.False((entry with { Option = null, Addon = "x" }).IsDriver);
        Assert.Equal("OverlaysOff", read.Option!.Option);
        Assert.Equal([new HistoryValue("OverlayTestMode", null, 5)], read.Option.Values);
        Assert.DoesNotContain("isDriver", json, StringComparison.OrdinalIgnoreCase);
    }
}
