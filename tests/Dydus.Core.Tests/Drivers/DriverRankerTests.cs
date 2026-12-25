using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Drivers;

public class DriverRankerTests
{
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26300);

    // Intel AX210 on the dev PC: driver 24.40.0.4 (2026-04-13), matched on ...&SUBSYS_00208086.
    private const string Ax210Subsys = "PCI\\VEN_8086&DEV_2725&SUBSYS_00208086";
    private const string Ax210Dev = "PCI\\VEN_8086&DEV_2725";

    private static readonly Lazy<HardwareDump> _devPc = new(() => FixtureDumps.Load(FixtureDumps.DevPc));

    private static Device Ax210() => FixtureDumps.DeviceWithHardwareId(_devPc.Value, Ax210Subsys);

    private static DriverCandidate Candidate(
        string version,
        string date,
        string[]? ids = null,
        string arch = "amd64",
        int? minBuild = 19041,
        string id = "c1") => new()
        {
            Source = "Test",
            Id = id,
            Title = $"Test driver ({version})",
            Version = DriverVersion.ParseOrNull(version)!.Value,
            Date = DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture),
            Architectures = [arch],
            MinOsBuild = minBuild,
            HardwareIds = ids ?? [Ax210Subsys.ToLowerInvariant()],
        };

    [Fact]
    public void Fixture_Ax210_HasExpectedInstalledDriver()
    {
        var device = Ax210();

        Assert.Equal("24.40.0.4", device.Driver!.Version);
        Assert.Equal(new DateOnly(2026, 4, 13), device.Driver.Date);
        Assert.Equal(1, DriverRanker.InstalledMatchIndex(device));
    }

    [Fact]
    public void NewerMatchingDriver_IsOffered()
    {
        var result = DriverRanker.Check(Ax210(), _win11, [Candidate("24.70.0.3", "2026-09-01")]);

        Assert.Equal(UpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal(new DriverVersion(24, 70, 0, 3), result.Best!.Candidate.Version);
        Assert.Equal(Ax210Subsys, result.Best.MatchedId);
        Assert.False(result.ManualOnly);
    }

    /// <summary>Windows did not say which driver the device has, so nothing can be called newer.</summary>
    [Fact]
    public void AnUnreadDriver_IsNotNoDriver()
    {
        foreach (var device in new[] { Ax210() with { Driver = null }, Ax210() with { Driver = Ax210().Driver! with { InfPath = null } } })
        {
            var result = DriverRanker.Check(device with { DriverUnread = true }, _win11, [Candidate("24.70.0.3", "2026-09-01")]);

            Assert.Null(result.Best);
            Assert.Equal(RejectReason.NotNewerVersion, Assert.Single(result.Rejected).Reason);
        }
    }

    private static DriverCandidate FromSource(string source, string version = "24.70.0.3", bool makerPackage = false) =>
        Candidate(version, "2026-09-01", id: source) with
        {
            Source = source,
            Download = makerPackage ? new PackageDownload(new Uri("https://downloads.example.com/p.exe"), "p.exe", new byte[32], null) : null,
        };

    [Fact]
    public void OnATie_TheMakersPackageWins_ThenTheCatalog_ThenWindowsUpdate()
    {
        var wua = FromSource(DriverCandidate.WindowsUpdateSourceName);
        var catalog = FromSource("Microsoft Update Catalog");
        var maker = FromSource("HP", makerPackage: true);

        Assert.Same(maker, DriverRanker.Check(Ax210(), _win11, [wua, catalog, maker]).Best!.Candidate);
        Assert.Same(catalog, DriverRanker.Check(Ax210(), _win11, [wua, catalog]).Best!.Candidate);
    }

    /// <summary>Intel's list names only the day a package was published, which is always later than the driver's own date.</summary>
    [Fact]
    public void APublishedDate_NeverWinsATie_ButTheHigherVersionDoes()
    {
        var intel = FromSource("Intel", makerPackage: true) with { Date = new DateOnly(2026, 12, 8), DateIsRelease = true };
        var catalog = FromSource("Microsoft Update Catalog");
        var older = FromSource("Microsoft Update Catalog", "24.60.0.9") with { Date = new DateOnly(2027, 1, 1) };

        Assert.Same(catalog, DriverRanker.Check(Ax210(), _win11, [intel, catalog]).Best!.Candidate);
        Assert.Same(intel, DriverRanker.Check(Ax210(), _win11, [intel, older]).Best!.Candidate);
        Assert.Same(intel, DriverRanker.Check(Ax210(), _win11, [intel]).Best!.Candidate);
    }

    [Fact]
    public void TwoMakers_AreComparedByVersion_NotByWhichIdTheyName()
    {
        var dell = FromSource("Dell", "24.90.0.1", makerPackage: true) with { HardwareIds = ["PCI\\VEN_8086&DEV_2725&CC_0280"] };
        var intel = FromSource("Intel", "24.80.0.1", makerPackage: true);
        var device = Ax210() with { Driver = null };

        Assert.Same(dell, DriverRanker.Check(device, _win11, [intel, dell]).Best!.Candidate);
    }

    [Fact]
    public void AMakersNewerPackageOnAGeneralId_BeatsAnOlderExactOne()
    {
        // Dell names most devices without the subsystem; the INF in its package may well list it.
        var device = Ax210() with { Driver = null };
        var maker = FromSource("Dell", "24.90.0.1", makerPackage: true) with { HardwareIds = ["PCI\\VEN_8086&DEV_2725&CC_0280"] };
        var exact = FromSource("Microsoft Update Catalog");

        Assert.Same(maker, DriverRanker.Check(device, _win11, [exact, maker]).Best!.Candidate);
        Assert.Same(exact, DriverRanker.Check(device, _win11, [exact with { Id = "x", HardwareIds = maker.HardwareIds, Version = maker.Version }, exact]).Best!.Candidate);
    }

    /// <summary>Intel's graphics: its list has the INF's own IDs, so a general driver is known as one.</summary>
    [Fact]
    public void AMakersPackageWithExactIds_StandsWithTheCatalog_MatchBeforeVersion()
    {
        var device = Ax210() with { Driver = null };
        var board = FromSource("Microsoft Update Catalog");
        var general = FromSource("Intel", "24.90.0.1", makerPackage: true) with { HardwareIds = ["PCI\\VEN_8086&DEV_2725"], ExactIds = true, DateIsRelease = true, Date = new DateOnly(2027, 1, 1) };

        Assert.Same(board, DriverRanker.Check(device, _win11, [general, board]).Best!.Candidate);
        Assert.Same(general, DriverRanker.Check(device, _win11, [general]).Best!.Candidate);

        // The same match: the version decides, and the catalog's package when that is the same too.
        var alsoGeneral = board with { HardwareIds = general.HardwareIds };
        Assert.Same(general, DriverRanker.Check(device, _win11, [alsoGeneral, general]).Best!.Candidate);
        Assert.Same(alsoGeneral, DriverRanker.Check(device, _win11, [general with { Version = alsoGeneral.Version }, alsoGeneral]).Best!.Candidate);
    }

    [Fact]
    public void ANewerVersion_StillBeatsTheMakersPackage()
    {
        var newer = FromSource(DriverCandidate.WindowsUpdateSourceName, "24.80.0.1");

        Assert.Same(newer, DriverRanker.Check(Ax210(), _win11, [FromSource("HP", makerPackage: true), newer]).Best!.Candidate);
    }

    [Fact]
    public void SameVersion_IsUpToDate()
    {
        var result = DriverRanker.Check(Ax210(), _win11, [Candidate("24.40.0.4", "2026-04-13")]);

        Assert.Equal(UpdateStatus.UpToDate, result.Status);
        Assert.Null(result.Best);
        Assert.Equal(RejectReason.NotNewerVersion, Assert.Single(result.Rejected).Reason);
    }

    [Fact]
    public void OlderVersion_IsNeverOffered()
    {
        var result = DriverRanker.Check(Ax210(), _win11, [Candidate("23.170.0.1", "2027-01-01")]);

        Assert.Equal(UpdateStatus.UpToDate, result.Status);
        Assert.Equal(RejectReason.NotNewerVersion, Assert.Single(result.Rejected).Reason);
    }

    [Fact]
    public void HigherVersionWithOlderDate_IsRejected()
    {
        var result = DriverRanker.Check(Ax210(), _win11, [Candidate("24.50.0.1", "2026-01-01")]);

        Assert.Equal(RejectReason.OlderDate, Assert.Single(result.Rejected).Reason);
    }

    [Fact]
    public void HigherVersionWithSameDate_IsOffered() =>
        Assert.Equal(
            UpdateStatus.UpdateAvailable,
            DriverRanker.Check(Ax210(), _win11, [Candidate("24.40.0.5", "2026-04-13")]).Status);

    [Fact]
    public void LessSpecificMatchThanInstalled_IsRejected()
    {
        // The installed driver matched with SUBSYS; a DEV-only package is a generic one.
        var result = DriverRanker.Check(Ax210(), _win11, [Candidate("25.0.0.1", "2026-10-01", ids: [Ax210Dev, "PCI\\VEN_8086&DEV_2725&CC_0280"])]);

        Assert.Equal(UpdateStatus.UpToDate, result.Status);
        Assert.Equal(RejectReason.LessSpecificMatch, Assert.Single(result.Rejected).Reason);
    }

    [Fact]
    public void CompatibleIdOnlyMatch_IgnoredWhenDriverIsInstalled()
    {
        // PCI\VEN_8086&DEV_2725 is a compatible ID of the AX210; the device has a working driver.
        var result = DriverRanker.Check(Ax210(), _win11, [Candidate("25.0.0.1", "2026-10-01", ids: [Ax210Dev])]);

        Assert.Equal(UpdateStatus.NotFound, result.Status);
        Assert.Equal(RejectReason.NoIdMatch, Assert.Single(result.Rejected).Reason);
    }

    // Intel ME Interface on the dev PC: driver 2603.9.4.0 (2026-01-13) matched on the compatible ID
    // PCI\VEN_8086&DEV_43E0, the form Intel's INF uses.
    private const string MeiDev = "PCI\\VEN_8086&DEV_43E0";

    private static Device Mei() => FixtureDumps.DeviceWithHardwareId(_devPc.Value, "PCI\\VEN_8086&DEV_43E0&SUBSYS_1C3A1458");

    [Fact]
    public void Fixture_Mei_MatchedOnACompatibleId()
    {
        var device = Mei();

        Assert.Equal(MeiDev, device.Driver!.MatchingDeviceId);
        Assert.Equal(device.HardwareIds.Count + 1, DriverRanker.InstalledMatchIndex(device));
        Assert.Equal(MeiDev, DriverRanker.UsableIds(device)[^1]);
    }

    [Fact]
    public void InstalledCompatibleMatch_NewerDriverForThatIdIsOffered()
    {
        var result = DriverRanker.Check(Mei(), _win11, [Candidate("2626.1.0.0", "2026-06-30", ids: [MeiDev])]);

        Assert.Equal(UpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal(MeiDev, result.Best!.MatchedId);
    }

    [Fact]
    public void InstalledCompatibleMatch_SameVersionIsUpToDate()
    {
        var result = DriverRanker.Check(Mei(), _win11, [Candidate("2603.9.4.0", "2026-01-13", ids: [MeiDev])]);

        Assert.Equal(UpdateStatus.UpToDate, result.Status);
    }

    [Fact]
    public void InstalledCompatibleMatch_LessSpecificCompatibleIdsStayUnusable()
    {
        // PCI\VEN_8086&CC_078000 comes after the installed match: a class-wide driver, never an upgrade.
        var result = DriverRanker.Check(Mei(), _win11, [Candidate("9999.0.0.0", "2026-10-01", ids: ["PCI\\VEN_8086&CC_078000", "PCI\\VEN_8086"])]);

        Assert.Equal(UpdateStatus.NotFound, result.Status);
        Assert.Equal(RejectReason.NoIdMatch, Assert.Single(result.Rejected).Reason);
    }

    [Fact]
    public void CompatibleIdMatch_UsedForDeviceWithoutDriver()
    {
        var device = Ax210() with { Driver = null, ProblemCode = ProblemCodes.FailedInstall };

        var result = DriverRanker.Check(device, _win11, [Candidate("1.0.0.0", "2020-01-01", ids: [Ax210Dev])]);

        Assert.Equal(UpdateStatus.UpdateAvailable, result.Status);
        Assert.Equal(Ax210Dev, result.Best!.MatchedId);
        Assert.Equal(device.HardwareIds.Count + 1, result.Best.MatchIndex);
    }

    [Fact]
    public void WrongArchitecture_IsRejected() =>
        Assert.Equal(
            RejectReason.WrongArchitecture,
            Assert.Single(DriverRanker.Check(Ax210(), _win11, [Candidate("25.0.0.1", "2026-10-01", arch: "arm64")]).Rejected).Reason);

    [Theory]
    [InlineData(null)]
    [InlineData(26400)]
    public void UnknownOrTooNewOs_IsRejected(int? minBuild) =>
        Assert.Equal(
            RejectReason.UnsupportedOs,
            Assert.Single(DriverRanker.Check(Ax210(), _win11, [Candidate("25.0.0.1", "2026-10-01", minBuild: minBuild)]).Rejected).Reason);

    [Fact]
    public void NoCandidates_IsNotFound() =>
        Assert.Equal(UpdateStatus.NotFound, DriverRanker.Check(Ax210(), _win11, []).Status);

    [Fact]
    public void Best_IsMostSpecificThenHighestVersionThenNewestDate()
    {
        var device = Ax210() with { Driver = null };
        DriverCandidate[] candidates =
        [
            Candidate("24.50.0.1", "2026-10-01", id: "older-version-later-date"),
            Candidate("24.70.0.3", "2026-08-01", id: "new-early"),
            Candidate("24.90.0.1", "2026-09-01", ids: ["PCI\\VEN_8086&DEV_2725&CC_0280"], id: "newest-generic"),
            Candidate("24.70.0.3", "2026-09-01", id: "new-late"),
        ];

        // Windows would not take the generic one either: a more specific match has the better rank.
        Assert.Equal("new-late", DriverRanker.Check(device, _win11, candidates).Best!.Candidate.Id);
        Assert.Equal("newest-generic", DriverRanker.Check(device, _win11, [candidates[2]]).Best!.Candidate.Id);
    }

    [Fact]
    public void UnparsableInstalledVersion_IsNeverReplaced()
    {
        var device = Ax210() with { Driver = Ax210().Driver! with { Version = "garbage" } };

        var result = DriverRanker.Check(device, _win11, [Candidate("99.0.0.0", "2027-01-01")]);

        Assert.Equal(RejectReason.NotNewerVersion, Assert.Single(result.Rejected).Reason);
    }

    [Fact]
    public void StorageControllers_AreManualOnly()
    {
        var dump = FixtureDumps.Load(FixtureDumps.HyperVVm);
        var scsi = dump.Devices.First(d => d.ClassName == "SCSIAdapter");
        var candidate = Candidate("99.0.0.0", "2027-01-01", ids: [scsi.HardwareIds[0]]);

        var result = DriverRanker.Check(scsi, _win11, [candidate]);

        Assert.True(result.ManualOnly);
        Assert.False(DriverRanker.Check(Ax210(), _win11, []).ManualOnly);
    }

    private static readonly Guid _media = new("4d36e96c-e325-11ce-bfc1-08002be10318");

    private const string RealtekId = "HDAUDIO\\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1458A194";

    /// <summary>Realtek audio right after a Windows install: Microsoft's generic driver, matched on "any HD Audio codec".</summary>
    private static Device RealtekOnGeneric(string inf = "hdaudio.inf", string provider = "Microsoft", string matched = "HDAUDIO\\FUNC_01") => new()
    {
        InstanceId = RealtekId + "\\4&1",
        ClassName = "MEDIA",
        ClassGuid = _media,
        HardwareIds = [RealtekId + "&REV_1004", RealtekId],
        CompatibleIds = ["HDAUDIO\\FUNC_01&VEN_10EC&DEV_0897", "HDAUDIO\\FUNC_01&VEN_10EC", "HDAUDIO\\FUNC_01"],
        Driver = new InstalledDriver { Version = "10.0.26100.9818", Date = new DateOnly(2026, 8, 1), Provider = provider, InfPath = inf, MatchingDeviceId = matched },
    };

    private static DriverCandidate Realtek(string? provider = "Realtek Semiconductor Corp.", string[]? ids = null) =>
        Candidate("6.0.9805.1", "2025-03-04", ids ?? [RealtekId]) with { Provider = provider };

    [Fact]
    public void GenericWindowsDriver_IsReplacedByTheMakers_WithALowerVersionAndAnOlderDate()
    {
        var check = DriverRanker.Check(RealtekOnGeneric(), _win11, [Realtek()]);

        Assert.Equal((new DriverVersion(6, 0, 9805, 1), RealtekId), (check.Best!.Candidate.Version, check.Best.MatchedId));
        Assert.True(check.ReplacesGeneric);
    }

    [Theory]
    [InlineData("e0cbf06c-cd8b-4647-bb8a-263b43f0f974", true)] // Bluetooth
    [InlineData("4d36e972-e325-11ce-bfc1-08002be10318", true)] // Net
    [InlineData("5c4c3332-344d-483c-8739-259e934c9cc8", true)] // SoftwareComponent
    [InlineData("4d36e97b-e325-11ce-bfc1-08002be10318", false)] // SCSIAdapter
    [InlineData("36fc9e60-c465-11cf-8056-444553540000", false)] // USB
    [InlineData("ca3e7ab9-b4c3-4ae6-8251-579ef933890f", false)] // Camera
    [InlineData("745a17a0-74d3-11d0-b6fe-00a0c90f57da", false)] // HIDClass
    [InlineData(null, false)]
    public void GenericWindowsDriver_OfAnotherClass_IsReplacedOnlyWhereTheMakersDoesMore(string? deviceClass, bool offered)
    {
        var device = RealtekOnGeneric() with { ClassGuid = deviceClass is null ? null : new Guid(deviceClass) };

        var normal = DriverRanker.Check(device, _win11, [Realtek()]);

        Assert.Equal(offered, normal.Best is not null);
        Assert.Equal(offered, DriverRanker.MayReplaceGeneric(device, RealtekId));
        Assert.Equal(offered ? [] : [RejectReason.NotNewerVersion], normal.Rejected.Select(r => r.Reason));
        Assert.NotNull(DriverRanker.Check(device, _win11, [Realtek()], replaceGeneric: true).Best);
    }

    [Fact]
    public void MakersDriver_IsStillNeverReplacedByAnOlderOneOfTheMaker()
    {
        var device = RealtekOnGeneric("oem7.inf", "Realtek Semiconductor Corp.", RealtekId);
        device = device with { Driver = device.Driver! with { Version = "6.0.9900.1", Date = new DateOnly(2025, 9, 1) } };

        Assert.Equal(RejectReason.NotNewerVersion, Assert.Single(DriverRanker.Check(device, _win11, [Realtek()]).Rejected).Reason);
        Assert.False(DriverRanker.MayReplaceGeneric(device, RealtekId));
    }

    [Fact]
    public void ReplacesGeneric_OnAnOrdinaryUpdate_IsFalse()
    {
        var newer = Realtek() with { Version = new DriverVersion(11, 0, 0, 1) };

        Assert.False(DriverRanker.Check(RealtekOnGeneric(), _win11, [newer]).ReplacesGeneric);
        Assert.False(DriverRanker.Check(RealtekOnGeneric() with { Driver = null }, _win11, [Realtek()]).ReplacesGeneric);
        Assert.False(DriverRanker.Check(RealtekOnGeneric(), _win11, []).ReplacesGeneric);

        // The driver went in although its install was reported as failed: the row has the device as it is now.
        var check = DriverRanker.Check(RealtekOnGeneric(), _win11, [Realtek()]);
        Assert.False((check with { Device = RealtekOnGeneric("oem7.inf", "Realtek", RealtekId) with { Driver = new InstalledDriver { Version = "6.0.9805.1", Provider = "Realtek", InfPath = "oem7.inf", MatchingDeviceId = RealtekId } } }).ReplacesGeneric);
    }

    [Theory]
    [InlineData("oem5.inf", "Microsoft", "HDAUDIO\\FUNC_01")] // Not a driver that ships with Windows.
    [InlineData("hdaudio.inf", "Realtek", "HDAUDIO\\FUNC_01")] // Not Microsoft's.
    [InlineData("hdaudio.inf", "Microsoft", "HDAUDIO\\FUNC_01&VEN_10EC&DEV_0897")] // Made for this chip: maker's numbering.
    [InlineData("hdaudio.inf", "Microsoft", RealtekId)]
    public void ReplaceGeneric_InstalledDriverIsNotGeneric_StillNeverDowngrades(string inf, string provider, string matched)
    {
        var result = DriverRanker.Check(RealtekOnGeneric(inf, provider, matched), _win11, [Realtek()], replaceGeneric: true);

        Assert.Null(result.Best);
        Assert.Equal(RejectReason.NotNewerVersion, Assert.Single(result.Rejected).Reason);
    }

    [Theory]
    [InlineData("Microsoft", RealtekId)]
    [InlineData("Microsoft Corporation", RealtekId)]
    [InlineData(null, RealtekId)]
    [InlineData("Realtek", "HDAUDIO\\FUNC_01")]
    public void ReplaceGeneric_CandidateIsNotTheMakersOwn_IsComparedByVersion(string? provider, string id)
    {
        var result = DriverRanker.Check(RealtekOnGeneric(), _win11, [Realtek(provider, [id])], replaceGeneric: true);

        Assert.Null(result.Best);
    }

    private static UpdateStatus RestoreOver(string installedId, string[] hardwareIds, string[] compatibleIds, string candidateId)
    {
        var device = new Device
        {
            InstanceId = hardwareIds[0] + @"\1",
            HardwareIds = hardwareIds,
            CompatibleIds = compatibleIds,
            Driver = new InstalledDriver { Version = "10.0.26100.1", Date = new DateOnly(2024, 4, 1), Provider = "Microsoft", InfPath = "windows.inf", MatchingDeviceId = installedId },
        };
        return DriverRanker.Check(device, _win11, [Candidate("5.0.0.0", "2023-01-01", [candidateId]) with { Provider = "Contoso" }], replaceGeneric: true).Status;
    }

    [Theory]
    [InlineData("HID_DEVICE_SYSTEM_MOUSE", @"HID\VID_258A&PID_1007&MI_00", true)] // Generic, and yet a hardware ID.
    [InlineData("*PNP09FF", @"MONITOR\GBT2724", false)]
    [InlineData(@"BTHENUM\{0000110b-0000-1000-8000-00805f9b34fb}", @"BTHENUM\{0000110b-0000-1000-8000-00805f9b34fb}_VID&0001004c_PID&2024", true)]
    [InlineData("*PNP0C0A", @"ACPI\VEN_CTS&DEV_0001", false)]
    public void ReplaceGeneric_EveryKindOfMakersId_IsOffered(string installed, string makers, bool installedIsAHardwareId) =>
        Assert.Equal(
            UpdateStatus.UpdateAvailable,
            installedIsAHardwareId ? RestoreOver(installed, [makers, installed], [], makers) : RestoreOver(installed, [makers], [installed], makers));

    [Theory]
    [InlineData(@"ACPI\INT33A1", @"ACPI\VEN_INT&DEV_33A1")] // Windows' driver for this very chip.
    [InlineData("*PNP0501", @"ACPI\VEN_PNP&DEV_0501")] // A standard device: neither ID names a maker.
    [InlineData("*PNP0501", @"ACPI\PNP0501")]
    public void ReplaceGeneric_NoGenericDriverOrNoMakersId_IsComparedByVersion(string installed, string candidate) =>
        Assert.Equal(UpdateStatus.UpToDate, RestoreOver(installed, [candidate, installed], [], candidate));

    [Fact]
    public void ReplaceGeneric_SameMaker_StillNeverDowngrades()
    {
        var result = DriverRanker.Check(Ax210(), _win11, [Candidate("23.170.0.1", "2027-01-01") with { Provider = "Intel" }], replaceGeneric: true);

        Assert.Null(result.Best);
    }
}
