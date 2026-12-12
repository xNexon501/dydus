using Dydus.Core.Backup;
using Dydus.Core.DriverPackages;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.Backup;

public class MissingAddonsTests
{
    private const string Id = @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0897&SUBSYS_1458A194";
    private static readonly Guid _realtek = new("c3a63edd-2d27-4b66-b155-5e94b43d926a");
    private static readonly Guid _other = new("19f2e83e-4150-4cfe-aecd-1f4e17825139");
    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26100);

    private static Device Device(params string[] applied) => new()
    {
        InstanceId = Id + @"\1",
        HardwareIds = [Id + "&REV_1004", Id],
        CompatibleIds = [@"HDAUDIO\FUNC_01&VEN_10EC"],
        Driver = new InstalledDriver { Version = "6.0.9999.1", InfPath = "oem1.inf", MatchingDeviceId = Id },
        ExtensionConfigurations = [.. applied.Select(inf => $"{inf}:{Id},Install,01/01/2020,1.0.0.0")],
    };

    private static AddonExtension Extension(Guid extensionId, string version, int year, string id = Id, string title = "ext.inf") => new(
        extensionId,
        new DriverCandidate
        {
            Source = "Driver backup",
            Id = title,
            Title = title,
            Version = DriverVersion.ParseOrNull(version)!.Value,
            Date = new DateOnly(year, 1, 1),
            HardwareIds = [id],
        });

    private static StorePackage Stored(string published, Guid extensionId, string version, int year, string id = Id) => new()
    {
        PublishedName = published,
        OriginalName = "ext.inf",
        Inf = DriverInf.FromFile(InfFile.Parse($$"""
            [Version]
            Signature = "$WINDOWS NT$"
            Class = Extension
            ClassGuid = {e2f84ce7-8efa-411c-aa69-97454ca4cb57}
            ExtensionId = {{{extensionId}}}
            Provider = "Realtek"
            DriverVer = 01/01/{{year}},{{version}}

            [Manufacturer]
            "Realtek" = Models, NTamd64

            [Models.NTamd64]
            "Device" = Install, {{id}}
            """)),
    };

    [Fact]
    public void NothingApplied_IsMissing()
    {
        var offer = Assert.Single(MissingAddons.Find(Device(), [Extension(_realtek, "6.0.9075.1", 2020)], [], recorded: true, _win11));

        Assert.Equal(Id, offer.MatchedId);
        Assert.Equal(new DriverVersion(6, 0, 9075, 1), offer.Candidate.Version);
    }

    /// <summary>The retry: the INF reached the driver store, but Windows did not apply it.</summary>
    [Fact]
    public void OnlyStaged_IsMissingWhereWindowsRecordsIt_AndCountsAsThereWhereItDoesNot()
    {
        StorePackage[] store = [Stored("oem5.inf", _realtek, "6.0.9075.1", 2020)];

        Assert.Single(MissingAddons.Find(Device(), [Extension(_realtek, "6.0.9075.1", 2020)], store, recorded: true, _win11));
        Assert.Empty(MissingAddons.Find(Device(), [Extension(_realtek, "6.0.9075.1", 2020)], store, recorded: false, _win11));
    }

    [Fact]
    public void NotRecorded_StoredExtensionForAnotherDevice_DoesNotCount() =>
        Assert.Single(MissingAddons.Find(
            Device(), [Extension(_realtek, "6.0.9075.1", 2020)], [Stored("oem5.inf", _realtek, "6.0.9075.1", 2020, @"USB\VID_1038&PID_1600")], recorded: false, _win11));

    /// <summary>Date first, then version, as Windows chooses among the INFs of one ExtensionId.</summary>
    [Theory]
    [InlineData("6.0.9075.1", 2020, false)]
    [InlineData("6.0.9080.1", 2021, false)]
    [InlineData("6.0.9000.1", 2021, false)]
    [InlineData("6.0.9000.1", 2020, true)]
    [InlineData("6.0.9999.1", 2019, true)]
    public void Applied_OnlyAnOlderOneIsReplaced(string version, int year, bool missing)
    {
        var found = MissingAddons.Find(
            Device("oem5.inf"), [Extension(_realtek, "6.0.9075.1", 2020)], [Stored("oem5.inf", _realtek, version, year)], recorded: true, _win11);

        Assert.Equal(missing, found.Count == 1);
    }

    [Fact]
    public void AppliedExtensionOfAnotherKind_DoesNotCount() =>
        Assert.Single(MissingAddons.Find(
            Device("oem5.inf"), [Extension(_realtek, "6.0.9075.1", 2020)], [Stored("oem5.inf", _other, "9.0.0.0", 2026)], recorded: true, _win11));

    [Fact]
    public void SeveralExtensions_TheNewestOfEachKind_OnlyThoseThatFit()
    {
        var found = MissingAddons.Find(
            Device(),
            [
                Extension(_realtek, "6.0.9075.1", 2020, title: "old.inf"),
                Extension(_realtek, "6.0.9080.1", 2021, title: "new.inf"),
                Extension(_other, "1.0.0.0", 2020, @"HDAUDIO\FUNC_01&VEN_10EC", "compatible.inf"),
                Extension(Guid.NewGuid(), "1.0.0.0", 2020, @"USB\VID_1038&PID_1600", "foreign.inf"),
            ],
            [],
            recorded: true,
            _win11);

        Assert.Equal(["compatible.inf", "new.inf"], found.Select(f => f.Candidate.Title));
    }

    [Fact]
    public void AreRecorded_OnANewWindows_OrWhenAnyDeviceNamesOne()
    {
        var win10 = new TargetPlatform("amd64", 10, 0, 19045);
        Assert.False(MissingAddons.AreRecorded([Device()], win10));
        Assert.True(MissingAddons.AreRecorded([Device(), Device("oem5.inf")], win10));

        // Right after a reinstall no device may have an extension yet.
        Assert.True(MissingAddons.AreRecorded([Device()], _win11));
    }

    [Fact]
    public void StorageControllersChangedBy_OtherStorageDevicesWithTheMatchedId()
    {
        const string OtherId = "PCI\\OTHER";
        var candidate = Extension(_realtek, "1.0.0.0", 2020).Candidate with { HardwareIds = [Id, OtherId] };
        var extension = new DriverOffer(candidate, Id, 0);
        var storage = Device() with { InstanceId = "S1", ClassGuid = new Guid("4d36e97b-e325-11ce-bfc1-08002be10318") };
        Device[] present =
        [
            Device(),
            storage,
            storage with { InstanceId = "same ID and version", ExtensionConfigurations = [$"oem5.inf:{Id},Install,01/01/2020,1.0.0.0"] },
            storage with { InstanceId = "no driver", Driver = null },
            storage with { InstanceId = "another ID", HardwareIds = [OtherId] },
            Device() with { InstanceId = "audio twin" },
        ];

        Assert.Equal(["S1", "same ID and version"], MissingAddons.StorageControllersChangedBy(extension, Device(), present).Select(d => d.InstanceId));

        // With a disabled device Windows is asked by all IDs of the INF.
        Assert.Equal(
            ["S1", "same ID and version", "another ID"],
            MissingAddons.StorageControllersChangedBy(extension, Device(), [.. present, Device() with { InstanceId = "off", ProblemCode = ProblemCodes.Disabled }]).Select(d => d.InstanceId));
        Assert.Empty(MissingAddons.StorageControllersChangedBy(extension, storage, [storage]));
    }
}
