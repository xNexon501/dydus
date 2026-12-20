using Dydus.Core.Gpu;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Gpu;

public class MakerValuesTests
{
    private static InfFile Inf(string body) => InfFile.Parse($"""
        [Version]
        Signature = "$Windows NT$"

        {body}
        """);

    [Fact]
    public void Reads_the_four_bytes_amds_hdmi_audio_inf_writes()
    {
        // As in AtihdWT6.inf (AMD HDMI audio, 2026).
        var inf = Inf("""
            [HdAudModel.PowerSettings]
            HKR,PowerSettings,ConservationIdleTime,1,0A,00,00,00
            HKR,PowerSettings,PerformanceIdleTime,1,0A,00,00,00
            HKR,PowerSettings,IdlePowerState,1,03,00,00,00
            """);

        Assert.Equal(10u, MakerValues.PowerSetting(inf, "ConservationIdleTime"));
        Assert.Equal(10u, MakerValues.PowerSetting(inf, "performanceidletime"));
    }

    [Fact]
    public void Reads_a_short_last_byte_and_a_dword()
    {
        // HDXGigabyte.inf writes "00,00,00,0".
        var inf = Inf("""
            [A]
            HKR,PowerSettings,ConservationIdleTime,1,00,00,00,0 ; not on battery
            HKR,PowerSettings,PerformanceIdleTime,0x00010001,4
            """);

        Assert.Equal(0u, MakerValues.PowerSetting(inf, "ConservationIdleTime"));
        Assert.Equal(4u, MakerValues.PowerSetting(inf, "PerformanceIdleTime"));
    }

    [Fact]
    public void A_value_the_inf_does_not_set_is_null()
    {
        Assert.Null(MakerValues.PowerSetting(Inf("[A]\nHKR,,Foo,1,01,00,00,00"), "ConservationIdleTime"));
    }

    [Fact]
    public void Two_different_values_or_an_unread_form_are_refused()
    {
        var two = Inf("""
            [A]
            HKR,PowerSettings,ConservationIdleTime,1,0A,00,00,00
            [B]
            HKR,PowerSettings,ConservationIdleTime,1,04,00,00,00
            """);
        Assert.Throws<InvalidDataException>(() => MakerValues.PowerSetting(two, "ConservationIdleTime"));
        Assert.Throws<InvalidDataException>(() => MakerValues.PowerSetting(Inf("[A]\nHKR,PowerSettings,ConservationIdleTime,1,0A,00"), "ConservationIdleTime"));
        Assert.Throws<InvalidDataException>(() => MakerValues.PowerSetting(Inf("[A]\nHKR,PowerSettings,ConservationIdleTime,0,\"10\""), "ConservationIdleTime"));
    }

    [Fact]
    public void Same_value_twice_is_one_value()
    {
        var inf = Inf("""
            [A]
            HKR,PowerSettings,ConservationIdleTime,1,0A,00,00,00
            [B]
            HKR,PowerSettings,ConservationIdleTime,1,0a,00,00,00
            """);

        Assert.Equal(10u, MakerValues.PowerSetting(inf, "ConservationIdleTime"));
    }

    // The service part of amdfendr.inf (AMD 26.12.1).
    private const string Fendr = """
        [AMDFENDR_INSTALL.Services]
        AddService = amdfendrmgr,0x00000002,amdfendrmgr_ServiceInstallSection
        AddService = amdfendr,0x00000000,amdfendr_ServiceInstallSection
        AddService = AMD Crash Defender Service, 0x00000800, amdfendrsr_Generic_Service_Inst, amdfendrsr_EventLog_Inst

        [amdfendr_ServiceInstallSection]
        ServiceType    = %SERVICE_KERNEL_DRIVER%
        StartType      = %SERVICE_DEMAND_START%

        [amdfendrsr_Generic_Service_Inst]
        ServiceType    = 0x10
        StartType      = 2

        [Strings]
        SERVICE_KERNEL_DRIVER = 1
        SERVICE_DEMAND_START = 3
        """;

    [Fact]
    public void Reads_the_start_type_of_a_service_from_its_install_section()
    {
        var inf = Inf(Fendr);

        Assert.Equal(2, MakerValues.StartType(inf, "AMD Crash Defender Service"));
        Assert.Equal(3, MakerValues.StartType(inf, "amdfendr"));
    }

    [Fact]
    public void A_service_the_inf_does_not_install_or_without_a_start_type_is_refused()
    {
        Assert.Throws<InvalidDataException>(() => MakerValues.StartType(Inf(Fendr), "AMDXE"));

        // amdfendrmgr's section is missing here.
        Assert.Throws<InvalidDataException>(() => MakerValues.StartType(Inf(Fendr), "amdfendrmgr"));
        Assert.Throws<InvalidDataException>(() => MakerValues.StartType(Inf("[S]\nAddService = X,0,X_Inst\n[X_Inst]\nStartType = 7"), "X"));
    }
}
