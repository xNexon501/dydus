using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Inf;

public class DriverInfTests
{
    // Hand-written in the shape of a real vendor network INF (real vendor INFs are not committed).
    private const string ContosoNet = """
        ; Contoso network adapter
        [Version]
        Signature   = "$WINDOWS NT$"
        Class       = Net
        ClassGuid   = {4d36e972-e325-11ce-bfc1-08002be10318}
        Provider    = %Contoso%
        CatalogFile = contoso.cat
        DriverVer   = 04/12/2026,24.40.0.4
        PnpLockdown = 1

        [Manufacturer]
        %Contoso% = Contoso, NTamd64.10.0...19041, NTamd64.10.0...22000, NTarm64.10.0...22000

        [Contoso.NTamd64.10.0...19041]
        %Dev.Desc%     = Install_Win10, PCI\VEN_1234&DEV_0001&SUBSYS_00011234
        %Dev.Desc%     = Install_Win10, PCI\VEN_1234&DEV_0001

        [Contoso.NTamd64.10.0...22000]
        %Dev.Desc%     = Install_Win11, PCI\VEN_1234&DEV_0001&SUBSYS_00011234
        %Dev.Desc%     = Install_Win11, PCI\VEN_1234&DEV_0001
        %Dev.DescCid%  = Install_Win11, , PCI\CC_0200

        [Contoso.NTarm64.10.0...22000]
        %Dev.Desc%     = Install_Arm, PCI\VEN_1234&DEV_0001

        [Strings]
        Contoso     = "Contoso Ltd."
        Dev.Desc    = "Contoso(R) Gigabit Adapter"
        Dev.DescCid = "Contoso(R) Generic Adapter"
        """;

    private static DriverInf Contoso() => DriverInf.FromFile(InfFile.Parse(ContosoNet));

    [Fact]
    public void FromFile_ReadsVersionSection()
    {
        var inf = Contoso();

        Assert.True(inf.HasValidSignature);
        Assert.Equal("Contoso Ltd.", inf.Provider);
        Assert.Equal("Net", inf.Class);
        Assert.Equal(new Guid("4d36e972-e325-11ce-bfc1-08002be10318"), inf.ClassGuid);
        Assert.Equal(new DateOnly(2026, 4, 12), inf.DriverDate);
        Assert.Equal(new DriverVersion(24, 40, 0, 4), inf.DriverVersion);
        Assert.Null(inf.ExtensionId);
    }

    [Fact]
    public void FromFile_ReadsExtensionId()
    {
        var inf = DriverInf.FromFile(InfFile.Parse("""
            [Version]
            Signature   = "$WINDOWS NT$"
            Class       = Extension
            ClassGuid   = {e2f84ce7-8efa-411c-aa69-97454ca4cb57}
            ExtensionId = {%ExtId%}
            [Strings]
            ExtId = "6d5a1b0e-2c3f-4a7b-9e8d-1f2a3b4c5d6e"
            """));

        Assert.Equal(new Guid("6d5a1b0e-2c3f-4a7b-9e8d-1f2a3b4c5d6e"), inf.ExtensionId);
    }

    [Fact]
    public void FromFile_ReadsManufacturerDecorations()
    {
        var mfg = Assert.Single(Contoso().Manufacturers);

        Assert.Equal("Contoso Ltd.", mfg.Name);
        Assert.Equal("Contoso", mfg.ModelsSection);
        Assert.Equal(["NTamd64.10.0...19041", "NTamd64.10.0...22000", "NTarm64.10.0...22000"], mfg.Decorations.Select(d => d.Text));
    }

    [Fact]
    public void GetModels_Windows11_PicksHighestApplicableBuild()
    {
        var models = Contoso().GetModels(new TargetPlatform("amd64", 10, 0, 26100));

        Assert.Equal(3, models.Count);
        Assert.All(models, m => Assert.Equal("Install_Win11", m.InstallSection));
        Assert.Equal("Contoso.NTamd64.10.0...22000", models[0].ModelsSection);
        Assert.Equal("Contoso(R) Gigabit Adapter", models[0].Description);
        Assert.Equal(["PCI\\VEN_1234&DEV_0001&SUBSYS_00011234"], models[0].DeviceIds);
        Assert.Equal(["PCI\\CC_0200"], models[2].DeviceIds);
    }

    [Fact]
    public void GetModels_Windows10_FallsBackToOlderBuildSection()
    {
        var models = Contoso().GetModels(new TargetPlatform("amd64", 10, 0, 19045));

        Assert.Equal(2, models.Count);
        Assert.All(models, m => Assert.Equal("Install_Win10", m.InstallSection));
    }

    [Fact]
    public void GetModels_TooOldBuild_NoModels() =>
        Assert.Empty(Contoso().GetModels(new TargetPlatform("amd64", 10, 0, 18363)));

    [Fact]
    public void AllDeviceIds_EveryModelsSection_WhateverThePlatform()
    {
        // No models for Windows 10 1909, yet the INF knows the device: the IDs come from every section.
        Assert.Equal(
            ["PCI\\CC_0200", "PCI\\VEN_1234&DEV_0001", "PCI\\VEN_1234&DEV_0001&SUBSYS_00011234"],
            Contoso().AllDeviceIds().Order(StringComparer.Ordinal));
    }

    [Fact]
    public void GetModels_Arm64_UsesArmSection()
    {
        var model = Assert.Single(Contoso().GetModels(new TargetPlatform("arm64", 10, 0, 26100)));

        Assert.Equal("Install_Arm", model.InstallSection);
    }

    [Fact]
    public void GetModels_UndecoratedManufacturer_OnlyOnX86()
    {
        var inf = DriverInf.FromFile(InfFile.Parse("""
            [Version]
            Signature = "$Chicago$"
            [Manufacturer]
            %Mfg% = Models
            [Models]
            Device = Install, USB\VID_1234&PID_0001
            [Strings]
            Mfg = Old Vendor
            """));

        Assert.Empty(inf.GetModels(new TargetPlatform("amd64", 10, 0, 26100)));
        Assert.Single(inf.GetModels(new TargetPlatform("x86", 10, 0, 19045)));
    }

    [Theory]
    [InlineData("Install")]
    [InlineData("Install.NT")]
    [InlineData("Install.NTamd64")]
    public void GetModels_ExcludeId_OfTheSectionWindowsUses(string section)
    {
        // In the shape of AMD's display INF: one laptop model with a chip the section installs everywhere else.
        var inf = DriverInf.FromFile(InfFile.Parse($"""
            [Manufacturer]
            %Mfg% = Models, NTamd64.10.0
            [Models.NTamd64.10.0]
            Device = Install, PCI\VEN_1002&DEV_1681&REV_08
            Other = Other, PCI\VEN_1002&DEV_1682
            [{section}]
            ExcludeID = PCI\VEN_1002&DEV_1681&SUBSYS_382717AA&REV_08, %C3%
            [Strings]
            C3 = PCI\VEN_1002&DEV_1681&SUBSYS_382717AA&REV_C3
            """));

        var models = inf.GetModels(new TargetPlatform("amd64", 10, 0, 26100));

        Assert.Equal(["PCI\\VEN_1002&DEV_1681&SUBSYS_382717AA&REV_08", "PCI\\VEN_1002&DEV_1681&SUBSYS_382717AA&REV_C3"], models[0].ExcludedIds);
        Assert.Empty(models[1].ExcludedIds);
    }

    [Fact]
    public void GetModels_ExcludeId_OnlyOfTheMostExactSection()
    {
        var inf = DriverInf.FromFile(InfFile.Parse("""
            [Manufacturer]
            %Mfg% = Models, NTamd64.10.0
            [Models.NTamd64.10.0]
            Device = Install, PCI\VEN_1002&DEV_1681
            [Install]
            ExcludeID = PCI\VEN_1002&DEV_1681&SUBSYS_382717AA
            [Install.NTamd64]
            CopyFiles = Files
            """));

        Assert.Empty(Assert.Single(inf.GetModels(new TargetPlatform("amd64", 10, 0, 26100))).ExcludedIds);
    }

    [Fact]
    public void GetModels_ManufacturerNameForm()
    {
        var inf = DriverInf.FromFile(InfFile.Parse("""
            [Manufacturer]
            Vendor
            [Vendor]
            Device = Install, ACPI\VEN_ABCD
            """));

        var mfg = Assert.Single(inf.Manufacturers);
        Assert.Equal("Vendor", mfg.ModelsSection);
        Assert.Single(inf.GetModels(new TargetPlatform("x86", 10, 0, 19045)));
    }

    [Fact]
    public void GetModels_EmptyModelsSectionExcludesOs()
    {
        var inf = DriverInf.FromFile(InfFile.Parse("""
            [Manufacturer]
            %Mfg% = Models, NTamd64, NTamd64.10.0
            [Models.NTamd64]
            Device = Install, PCI\VEN_1234&DEV_0002
            [Models.NTamd64.10.0]
            """));

        Assert.Empty(inf.GetModels(new TargetPlatform("amd64", 10, 0, 26100)));
    }

    [Fact]
    public void FromFile_MissingOrBadVersionData_StaysNull()
    {
        var inf = DriverInf.FromFile(InfFile.Parse("""
            [Version]
            Signature = "$Something$"
            DriverVer = 13/45/2026, 1.2.3.4.5
            """));

        Assert.False(inf.HasValidSignature);
        Assert.Null(inf.DriverDate);
        Assert.Null(inf.DriverVersion);
        Assert.Null(inf.Provider);
        Assert.Empty(inf.Manufacturers);
    }

    [Fact]
    public void TargetPlatform_FromSystemInfo()
    {
        var system = new SystemInfo { OsVersion = "10.0.26300", OsBuild = 26300, Architecture = "X64" };

        Assert.Equal(new TargetPlatform("amd64", 10, 0, 26300), TargetPlatform.FromSystemInfo(system));
        Assert.Null(TargetPlatform.FromSystemInfo(system with { Architecture = "S390x" }));
    }
}
