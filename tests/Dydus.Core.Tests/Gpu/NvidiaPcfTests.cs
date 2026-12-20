using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Gpu;

public class NvidiaPcfTests
{
    private const string Subsys = @"PCI\VEN_10DE&DEV_1F14&SUBSYS_14321025";
    private const string Dev = @"PCI\VEN_10DE&DEV_1F14";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26200);
    private static readonly TargetPlatform _win10 = new("amd64", 10, 0, 19045);

    // The shape of NVIDIA's 621.47 notebook INFs (nvaci.inf): two models sections by Windows build, each model line
    // points at a numbered install section, and that section carries the NVSupport* flags itself.
    private static DriverInf Inf(string models26200, string models17134, string sections) => DriverInf.FromFile(InfFile.Parse($"""
        [Version]
        Signature = "$Windows NT$"
        Provider = %NVIDIA%
        Class = Display
        ClassGUID = {"{"}4d36e968-e325-11ce-bfc1-08002be10318{"}"}
        DriverVer = 12/01/2026, 32.0.15.9147

        [Manufacturer]
        %NVIDIA_A% = NVIDIA_Devices,NTamd64.10.0...17134,NTamd64.10.0...26200

        [NVIDIA_Devices.NTamd64.10.0...17134]
        {models17134}

        [NVIDIA_Devices.NTamd64.10.0...26200]
        {models26200}

        {sections}

        [Strings]
        NVIDIA = "NVIDIA"
        NVIDIA_A = "NVIDIA"
        NVIDIA_DEV = "NVIDIA GeForce RTX 2060"
        """));

    private const string WithFlag = """
        [Section005]
        CopyINF = nvpcf.inf
        NVSupportAnsel = 1
        NVSupportPCF = 1

        """;

    private const string WithoutFlag = """
        [Section007]
        NVSupportAnsel = 1

        """;

    private static Device Card(params string[] ids) => new() { InstanceId = $@"{Subsys}&REV_A1\4&1", HardwareIds = ids };

    private static NvidiaPcfDecision Decide(Device card, TargetPlatform platform, params (string Name, DriverInf Inf)[] infs) =>
        NvidiaPcf.Decide(card, infs, platform);

    [Fact]
    public void Passes_when_the_cards_section_sets_the_flag()
    {
        var inf = Inf($"%NVIDIA_DEV% = Section005, {Subsys}", $"%NVIDIA_DEV% = Section005, {Subsys}", WithFlag + WithoutFlag);

        var decision = Decide(Card(Subsys + "&REV_A1", Subsys, Dev), _win11, ("nvaci.inf", inf));

        Assert.True(decision.Pass);
        Assert.Contains("nvaci.inf [Section005]", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Does_not_pass_when_the_cards_section_lacks_the_flag()
    {
        var inf = Inf($"%NVIDIA_DEV% = Section007, {Subsys}", $"%NVIDIA_DEV% = Section007, {Subsys}", WithFlag + WithoutFlag);

        Assert.False(Decide(Card(Subsys, Dev), _win11, ("nvaci.inf", inf)).Pass);
    }

    [Fact]
    public void Reads_the_models_section_windows_picks_for_the_build()
    {
        // WHY: the two sections may send the same card to different install sections.
        var inf = Inf($"%NVIDIA_DEV% = Section005, {Subsys}", $"%NVIDIA_DEV% = Section007, {Subsys}", WithFlag + WithoutFlag);

        Assert.True(Decide(Card(Subsys), _win11, ("nvaci.inf", inf)).Pass);
        Assert.False(Decide(Card(Subsys), _win10, ("nvaci.inf", inf)).Pass);
    }

    [Fact]
    public void The_most_specific_id_any_inf_names_decides()
    {
        var oem = Inf($"%NVIDIA_DEV% = Section005, {Subsys}", "", WithFlag);
        var generic = Inf($"%NVIDIA_DEV% = Section007, {Dev}", "", WithoutFlag);

        Assert.True(Decide(Card(Subsys, Dev), _win11, ("nv_dispi.inf", generic), ("nvaci.inf", oem)).Pass);

        // Another maker's laptop with the same chip: only the generic line names it.
        var other = Card(@"PCI\VEN_10DE&DEV_1F14&SUBSYS_00001043", Dev);
        var decision = Decide(other, _win11, ("nv_dispi.inf", generic), ("nvaci.inf", oem));
        Assert.False(decision.Pass);
        Assert.Contains("nv_dispi.inf [Section007]", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Two_infs_naming_the_same_id_must_both_set_the_flag()
    {
        var one = Inf($"%NVIDIA_DEV% = Section005, {Subsys}", "", WithFlag);
        var two = Inf($"%NVIDIA_DEV% = Section007, {Subsys}", "", WithoutFlag);

        Assert.False(Decide(Card(Subsys), _win11, ("nvaci.inf", one), ("nvami.inf", two)).Pass);
        Assert.True(Decide(Card(Subsys), _win11, ("nvaci.inf", one), ("nvami.inf", one)).Pass);
    }

    [Fact]
    public void A_card_the_package_does_not_name_is_not_passed()
    {
        var inf = Inf($"%NVIDIA_DEV% = Section005, {Subsys}", "", WithFlag);

        var decision = Decide(Card(@"PCI\VEN_10DE&DEV_2786&SUBSYS_00001043"), _win11, ("nvaci.inf", inf));

        Assert.False(decision.Pass);
        Assert.Equal("the card is not in the package's display INFs", decision.Reason);
    }

    [Fact]
    public void The_architecture_decorated_install_section_wins()
    {
        var inf = Inf($"%NVIDIA_DEV% = Section005, {Subsys}", "", """
            [Section005]
            NVSupportPCF = 1

            [Section005.NTamd64]
            NVSupportAnsel = 1

            """);

        var decision = Decide(Card(Subsys), _win11, ("nvaci.inf", inf));

        Assert.False(decision.Pass);
        Assert.Contains("[Section005.NTamd64]", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_a_flag_of_one_counts()
    {
        var inf = Inf($"%NVIDIA_DEV% = Section005, {Subsys}", "", """
            [Section005]
            NVSupportPCF = 0

            """);

        Assert.False(Decide(Card(Subsys), _win11, ("nvaci.inf", inf)).Pass);
    }

    [Fact]
    public void Finds_the_platform_controller_by_its_hardware_id()
    {
        Device acpi = new() { InstanceId = @"ACPI\NVDA0820\NPCF", HardwareIds = [@"acpi\nvda0820", "*NVDA0820"] };
        Device other = new() { InstanceId = @"ACPI\PNP0C0A\1", HardwareIds = [@"ACPI\PNP0C0A"] };

        Assert.True(NvidiaPcf.PcHasDevice([other, acpi]));
        Assert.False(NvidiaPcf.PcHasDevice([other]));
    }

    [Fact]
    public void The_component_name_goes_last_on_the_command_line()
    {
        Assert.Equal(["-s", "-n", "Display.Driver", "HDAudio.Driver", "NVPCF"], GpuInstaller.Arguments(GpuVendor.Nvidia, pcf: true));
        Assert.Equal(["-s", "-n", "Display.Driver", "HDAudio.Driver", "Display.PhysX", "NVPCF"], GpuInstaller.Arguments(GpuVendor.Nvidia, [GpuOption.PhysX], pcf: true));
    }
}
