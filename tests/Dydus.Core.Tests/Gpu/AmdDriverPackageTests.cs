using Dydus.Core.Gpu;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Gpu;

public class AmdDriverPackageTests
{
    private const string Build = "25.10.45.29-261112a-206089C-AMD-Software-Adrenalin-Edition";

    // In the shape of the 26.11.2 display INF (u0206089.inf): the release sits in an AddReg section of the device install.
    private static InfFile Inf(params string[] releaseLines) => InfFile.Parse($$"""
        [Version]
        Signature = "$WINDOWS NT$"
        DriverVer = 11/17/2026, 32.0.21045.29003

        [ati2mtag_SoftwareDeviceSettings]
        HKR,,DDC2Disabled,%REG_DWORD%,0
        {{string.Join("\r\n", releaseLines)}}
        HKR,,BuildNumber,,"09700"

        [ati2mtag_Desktop_SoftwareDeviceSettings]
        HKR,,RadeonSoftwareVersion,,"26.11.2"

        [Strings]
        REG_DWORD = 0x00010001
        """);

    [Fact]
    public void The_offered_build_matches()
    {
        Assert.Null(AmdDriverPackage.ReleaseMismatch(Inf($"HKR,,ReleaseVersion,,\"{Build}\""), Build));
    }

    [Fact]
    public void Case_and_surrounding_spaces_do_not_matter()
    {
        Assert.Null(AmdDriverPackage.ReleaseMismatch(Inf($"hkr, ,releaseversion,,\" {Build.ToUpperInvariant()} \""), " " + Build));
    }

    [Fact]
    public void Another_build_is_refused()
    {
        string? reason = AmdDriverPackage.ReleaseMismatch(Inf("HKR,,ReleaseVersion,,\"26.20.29.02-261112a-206090C-AMD-Software-Adrenalin-Edition\""), Build);

        Assert.Equal($"the display driver is release 26.20.29.02-261112a-206090C-AMD-Software-Adrenalin-Edition, not the offered {Build}", reason);
    }

    [Fact]
    public void A_build_with_the_same_numbers_but_another_suffix_is_refused()
    {
        Assert.NotNull(AmdDriverPackage.ReleaseMismatch(Inf("HKR,,ReleaseVersion,,\"25.10.45.29-261112a-206089C-AMD-Software-PRO-Edition\""), Build));
    }

    [Fact]
    public void An_inf_without_a_release_is_refused()
    {
        Assert.Equal("the display driver names no AMD release", AmdDriverPackage.ReleaseMismatch(Inf(), Build));
    }

    [Fact]
    public void Two_different_releases_are_refused()
    {
        var inf = Inf($"HKR,,ReleaseVersion,,\"{Build}\"", "HKR,,ReleaseVersion,,\"25.10.45.30-x\"");

        Assert.Equal("the display driver names 2 different AMD releases", AmdDriverPackage.ReleaseMismatch(inf, Build));
    }

    [Fact]
    public void A_release_value_under_a_subkey_does_not_count()
    {
        Assert.Equal("the display driver names no AMD release", AmdDriverPackage.ReleaseMismatch(Inf($"HKR,UMD,ReleaseVersion,,\"{Build}\""), Build));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void An_offer_without_a_build_is_refused(string? build)
    {
        Assert.NotNull(AmdDriverPackage.ReleaseMismatch(Inf($"HKR,,ReleaseVersion,,\"{Build}\""), build));
    }

    [Fact]
    public void Only_the_display_and_hdmi_audio_folders_are_taken()
    {
        Assert.Equal(["Packages/Drivers/Display", "Packages/Drivers/Audio/hdmi"], AmdDriverPackage.Folders);
    }
    [Theory]
    [InlineData("Packages/Drivers/Display/WT6A_INF/u0206089.inf", true)]
    [InlineData("Packages/Drivers/Display/WT6A_INF/amdfendr/amdfendr.inf", true)]
    [InlineData("packages/drivers/display/WT6A_INF/AMDXE/amdxe.sys", true)]
    [InlineData("Packages/Drivers/Display/WT6A_INF/amdfdans/x64/a.dll", true)]
    [InlineData("Packages/Drivers/Display/WT6A_INF/B206089/amdkmdag.sys", false)]
    [InlineData("Packages/Drivers/Display/WT6A_INF/amdfendrx/a.sys", false)]
    [InlineData("Packages/Drivers/Audio/hdmi/wt64a/AtihdWT6.inf", false)]
    [InlineData("Packages/Drivers/DisplayOther/amdxe/amdxe.sys", false)]
    public void For_a_part_only_its_folder_and_the_infs_are_taken(string path, bool taken) => Assert.Equal(taken, AmdDriverPackage.IsForParts(path));

    [Theory]
    [InlineData("Packages/Drivers/Display/WT6A_INF/B026884/ccc2_install.exe", true)]
    [InlineData("packages/drivers/display/WT6A_INF/B1/CCC2_Install.exe", true)]
    [InlineData("Packages/Drivers/Display/WT6A_INF/B026884/xccc2_install.exe", false)]
    [InlineData("Packages/Apps/ccc2_install.exe", false)]
    public void The_app_is_found_only_next_to_the_display_driver(string path, bool found)
    {
        Assert.Equal(found, AmdDriverPackage.IsAppInstaller(path));
        Assert.False(AmdDriverPackage.IsForParts(path));
    }

    [Theory]
    [InlineData(AmdDriverPackage.AppUpgradeCode, "25.10.45.35", null)]
    [InlineData("{a837e2b7-5ba6-4286-bc21-a002fcdd9a85}", " 25.10.45.35 ", null)]
    [InlineData(AmdDriverPackage.AppUpgradeCode, "25.10.45.3", "AMD Software is for release 25.10.45.3, not for 25.10.45.35")]
    [InlineData(AmdDriverPackage.AppUpgradeCode, null, "AMD Software is for release ?, not for 25.10.45.35")]
    [InlineData("{C3B77F8F-F1FB-4CB6-8098-5AC21D8C5F36}", "25.10.45.35", "it is not AMD Software")]
    [InlineData(null, "25.10.45.35", "it is not AMD Software")]
    public void The_app_must_be_of_the_drivers_own_release(string? upgradeCode, string? version, string? expected)
    {
        var properties = new Dictionary<string, string>();
        if (upgradeCode is not null)
        {
            properties["UpgradeCode"] = upgradeCode;
        }

        if (version is not null)
        {
            properties["CNVersion"] = version;
        }

        Assert.Equal(expected, AmdDriverPackage.AppMismatch(properties, "25.10.45.35-261204a-206915C-AMD-Software-Adrenalin-Edition"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("-261204a")]
    public void The_app_fits_no_release_without_a_number(string? internalBuild) =>
        Assert.NotNull(AmdDriverPackage.AppMismatch(new Dictionary<string, string> { ["UpgradeCode"] = AmdDriverPackage.AppUpgradeCode, ["CNVersion"] = "" }, internalBuild));
}
