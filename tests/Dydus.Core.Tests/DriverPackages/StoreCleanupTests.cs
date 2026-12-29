using Dydus.Core.DriverPackages;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Tests.DriverPackages;

public class StoreCleanupTests
{
    private const string NetClass = "{4d36e972-e325-11ce-bfc1-08002be10318}";
    private const string ExtensionClass = "{e2f84ce7-8efa-411c-aa69-97454ca4cb57}";
    private const string ExtensionA = "{6d5a1b0e-2c3f-4a7b-9e8d-1f2a3b4c5d6e}";
    private const string DeviceId = @"PCI\VEN_1234&DEV_0001";
    private const string SecondId = @"PCI\VEN_1234&DEV_0002";

    private static readonly TargetPlatform _win11 = new("amd64", 10, 0, 26100);

    /// <summary>A package in the shape of a real vendor INF, with one amd64 models section.</summary>
    private static StorePackage Package(
        string published,
        string version,
        string date = "01/15/2026",
        string original = "contoso.inf",
        string provider = "Contoso",
        string cls = "Net",
        string? classGuid = NetClass,
        string? extensionId = null,
        string ids = DeviceId,
        long? size = 1000)
    {
        string text = $"""
            [Version]
            Signature = "$WINDOWS NT$"
            Class     = {cls}
            {(classGuid is null ? "" : $"ClassGuid = {classGuid}")}
            {(extensionId is null ? "" : $"ExtensionId = {extensionId}")}
            Provider  = {provider}
            DriverVer = {date},{version}

            [Manufacturer]
            {provider} = Models, NTamd64.10.0...19041

            [Models.NTamd64.10.0...19041]
            {(ids.Length == 0 ? "" : $"Device = Install, {ids}")}
            """;
        return new StorePackage
        {
            PublishedName = published,
            OriginalName = original,
            Inf = DriverInf.FromFile(InfFile.Parse(text)),
            Size = size,
        };
    }

    private static Device DeviceUsing(string? inf, string id = DeviceId, string instance = @"PCI\VEN_1234&DEV_0001\3&1&0") => new()
    {
        InstanceId = instance,
        FriendlyName = "Contoso Adapter",
        HardwareIds = [id + "&SUBSYS_00011234", id],
        Driver = inf is null ? null : new InstalledDriver { InfPath = inf, Version = "1.0.0.0" },
    };

    private static IReadOnlyList<CleanupCandidate> Find(StorePackage[] packages, Device[]? present = null, Device[]? notPresent = null) =>
        StoreCleanup.Find(packages, present ?? [], notPresent ?? [], _win11);

    /// <summary>Windows did not say what the device runs: it could be the old package.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnOlderVersionADeviceWithAnUnreadDriverMayUse_IsKept(bool connected)
    {
        var device = DeviceUsing(null) with { DriverUnread = true };

        Assert.Empty(Find([Package("oem1.inf", "1.0.0.0"), Package("oem2.inf", "2.0.0.0")], connected ? [device] : [], connected ? [] : [device]));
    }

    [Fact]
    public void AnUnreadDriver_KeepsOnlyPackagesForThatDevice_UnlessItsIdsAreMissingToo()
    {
        StorePackage[] packages = [Package("oem1.inf", "1.0.0.0"), Package("oem2.inf", "2.0.0.0")];
        var other = DeviceUsing(null, id: @"PCI\VEN_9999&DEV_0001") with { DriverUnread = true };

        Assert.Equal("oem1.inf", Assert.Single(Find(packages, [other])).Package.PublishedName);
        Assert.Empty(Find(packages, [other with { HardwareIds = [] }]));
    }

    [Fact]
    public void OlderUnusedVersion_IsCandidate_WithTheNewestNamed()
    {
        var candidates = Find(
            [Package("oem1.inf", "1.0.0.0"), Package("oem2.inf", "2.0.0.0"), Package("oem3.inf", "3.0.0.0")],
            present: [DeviceUsing("oem3.inf")]);

        Assert.Equal(["oem1.inf", "oem2.inf"], candidates.Select(c => c.Package.PublishedName));
        Assert.All(candidates, c =>
        {
            Assert.Equal(CleanupReason.OlderVersion, c.Reason);
            Assert.Equal("oem3.inf", c.Newer!.PublishedName);
        });
    }

    [Fact]
    public void NewestVersion_IsNeverCandidate_EvenWhenNoDeviceUsesIt()
    {
        var candidates = Find([Package("oem1.inf", "1.0.0.0"), Package("oem2.inf", "2.0.0.0")]);

        Assert.Equal("oem1.inf", Assert.Single(candidates).Package.PublishedName);
    }

    [Fact]
    public void OnlyPackage_WithoutDevice_IsKept()
    {
        // e.g. preloaded by the PC maker for hardware that is not there yet.
        Assert.Empty(Find([Package("oem1.inf", "1.0.0.0")]));
    }

    [Fact]
    public void OlderVersion_UsedByPresentDevice_IsKept()
    {
        Assert.Empty(Find(
            [Package("oem1.inf", "1.0.0.0"), Package("oem2.inf", "2.0.0.0")],
            present: [DeviceUsing("oem1.inf"), DeviceUsing("oem2.inf", instance: @"PCI\VEN_1234&DEV_0001\3&1&1")]));
    }

    [Fact]
    public void DeviceInfPath_WithFolder_ComparesByFileName()
    {
        Assert.Empty(Find(
            [Package("oem1.inf", "1.0.0.0"), Package("oem2.inf", "2.0.0.0")],
            present: [DeviceUsing(@"C:\Windows\INF\OEM1.INF")]));
    }

    [Fact]
    public void SameVersion_LaterDate_IsNewer()
    {
        var candidates = Find([Package("oem1.inf", "1.0.0.0", "01/01/2026"), Package("oem2.inf", "1.0.0.0", "02/01/2026")]);

        Assert.Equal("oem1.inf", Assert.Single(candidates).Package.PublishedName);
    }

    [Fact]
    public void HigherVersion_WinsOverLaterDate_ForDriverPackages()
    {
        var candidates = Find([Package("oem1.inf", "1.0.0.0", "06/01/2026"), Package("oem2.inf", "2.0.0.0", "01/01/2026")]);

        Assert.Equal("oem1.inf", Assert.Single(candidates).Package.PublishedName);
    }

    [Fact]
    public void SameVersionAndDate_NeitherIsCandidate()
    {
        Assert.Empty(Find([Package("oem1.inf", "1.0.0.0"), Package("oem2.inf", "1.0.0.0")]));
    }

    [Theory]
    [InlineData("other.inf", "Contoso", "Net", NetClass)]
    [InlineData("contoso.inf", "Fabrikam", "Net", NetClass)]
    [InlineData("contoso.inf", "Contoso", "Bluetooth", "{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}")]
    public void NewerPackage_MustHaveSameNameProviderAndClass(string original, string provider, string cls, string classGuid)
    {
        Assert.Empty(Find([
            Package("oem1.inf", "1.0.0.0"),
            Package("oem2.inf", "2.0.0.0", original: original, provider: provider, cls: cls, classGuid: classGuid),
        ]));
    }

    [Fact]
    public void NameAndProvider_CompareIgnoringCase()
    {
        var candidates = Find([
            Package("oem1.inf", "1.0.0.0"),
            Package("oem2.inf", "2.0.0.0", original: "CONTOSO.INF", provider: "contoso"),
        ]);

        Assert.Single(candidates);
    }

    [Fact]
    public void AmdGraphicsInfs_RenamedEachRelease_AreOneDriver()
    {
        const string amd = "Advanced Micro Devices, Inc.";
        var candidates = Find(
            [
                Package("oem76.inf", "32.0.21045.29003", "11/17/2026", "amdwin-u0206089.inf", amd, "SoftwareComponent", null),
                Package("oem42.inf", "32.0.21045.35002", "12/10/2026", "amdwin-u0206915.inf", amd, "SoftwareComponent", null),
                Package("oem7.inf", "32.0.21045.29003", "11/17/2026", "u0206089.inf", amd, "Display", null),
                Package("oem8.inf", "32.0.21045.35002", "12/10/2026", "u0206915.inf", amd, "Display", null),
            ],
            present: [DeviceUsing("oem8.inf")]);

        Assert.Equal(
            [("oem76.inf", "oem42.inf"), ("oem7.inf", "oem8.inf")],
            candidates.Select(c => (c.Package.PublishedName, c.Newer!.PublishedName)));
    }

    [Theory]
    [InlineData("u0206089.inf", "u0206915.inf", true)]
    [InlineData("AMDWIN-U0206089.INF", "amdwin-u0206915.inf", true)]
    [InlineData("u0206089.inf", "amdwin-u0206915.inf", false)]
    [InlineData("u020608.inf", "u0206915.inf", false)]
    [InlineData("xu0206089.inf", "xu0206915.inf", false)]
    [InlineData("contoso.inf", "CONTOSO.INF", true)]
    public void SameDriverName_OnlyAmdsReleaseNumbers(string a, string b, bool same) =>
        Assert.Equal(same, StoreCleanup.SameDriverName(a, b));

    [Fact]
    public void AmdRenamedInfs_FromAnotherProvider_AreNotOneDriver()
    {
        Assert.Empty(Find([
            Package("oem1.inf", "1.0.0.0", original: "u0206089.inf", provider: "Contoso"),
            Package("oem2.inf", "2.0.0.0", original: "u0206915.inf", provider: "Fabrikam"),
        ]));
    }

    /// <summary>The newer version dropped the second device: the older package is the only driver for it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADroppedDeviceThisPcKnows_KeepsTheOlderPackage(bool connected)
    {
        var dropped = DeviceUsing(null, SecondId, @"PCI\VEN_1234&DEV_0002\3&1&1");

        Assert.Empty(Find(
            [Package("oem1.inf", "1.0.0.0", ids: $"{DeviceId}, {SecondId}"), Package("oem2.inf", "2.0.0.0")],
            connected ? [DeviceUsing("oem2.inf"), dropped] : [DeviceUsing("oem2.inf")],
            connected ? [] : [dropped]));
    }

    [Fact]
    public void ADroppedDeviceThisPcNeverHad_MakesTheOlderPackageACandidate_NotChosen()
    {
        var candidate = Assert.Single(Find(
            [Package("oem1.inf", "1.0.0.0", ids: $"{DeviceId}, {SecondId}"), Package("oem2.inf", "2.0.0.0")],
            present: [DeviceUsing("oem2.inf")]));

        Assert.Equal(("oem1.inf", CleanupReason.OlderForThisPc, "oem2.inf"), (candidate.Package.PublishedName, candidate.Reason, candidate.Newer!.PublishedName));
        Assert.False(candidate.ChosenByDefault);
    }

    /// <summary>A driver split in two: each part covers one device, and neither part is older than the other one's hardware.</summary>
    [Fact]
    public void ASplitDriver_OnlyThePackageFromBeforeTheSplitGoes()
    {
        var candidate = Assert.Single(Find(
            [
                Package("oem1.inf", "1.0.0.0", ids: $@"{DeviceId}, {SecondId}, PCI\VEN_1234&DEV_0003"),
                Package("oem2.inf", "2.0.0.0"),
                Package("oem3.inf", "3.0.0.0", ids: SecondId),
            ],
            present: [DeviceUsing("oem2.inf"), DeviceUsing("oem3.inf", SecondId, @"PCI\VEN_1234&DEV_0002\3&1&1")]));

        Assert.Equal(("oem1.inf", CleanupReason.OlderForThisPc), (candidate.Package.PublishedName, candidate.Reason));
    }

    /// <summary>
    /// The newest version dropped a device that is not connected, and only the one between supports it. That one is on the list for
    /// not connected devices: with both ticked the device would have no driver left.
    /// </summary>
    [Fact]
    public void ADroppedDeviceWhoseOnlyOtherPackageMayGoToo_KeepsTheOlderPackage()
    {
        var unplugged = DeviceUsing("oem2.inf", SecondId, @"PCI\VEN_1234&DEV_0002\3&1&1");

        var candidate = Assert.Single(Find(
            [
                Package("oem1.inf", "1.0.0.0", ids: $@"{DeviceId}, {SecondId}, PCI\VEN_1234&DEV_0003"),
                Package("oem2.inf", "2.0.0.0", ids: SecondId),
                Package("oem3.inf", "3.0.0.0"),
            ],
            present: [DeviceUsing("oem3.inf")],
            notPresent: [unplugged]));

        Assert.Equal(("oem2.inf", CleanupReason.NotConnectedOnly), (candidate.Package.PublishedName, candidate.Reason));
    }

    [Fact]
    public void NotConnectedNames_EachOnce_WithTheLastTime()
    {
        var day = new DateTimeOffset(2026, 10, 6, 12, 0, 0, TimeSpan.Zero);
        var stick = DeviceUsing("oem1.inf");
        var candidate = new CleanupCandidate(Package("oem1.inf", "1.0.0.0"), CleanupReason.NotConnectedOnly, null,
            [stick with { LastConnected = day }, stick with { LastConnected = day.AddDays(1) }, stick, stick with { FriendlyName = "Other" }]);

        Assert.Equal([("Contoso Adapter", day.AddDays(1)), ("Other", null)], candidate.NotConnectedNames());
    }

    [Fact]
    public void NewerPackage_SupportingMoreHardware_MakesOlderCandidate()
    {
        var candidate = Assert.Single(Find([
            Package("oem1.inf", "1.0.0.0"),
            Package("oem2.inf", "2.0.0.0", ids: $@"{DeviceId}, PCI\VEN_1234&DEV_0002"),
        ]));

        Assert.Equal("oem1.inf", candidate.Package.PublishedName);
    }

    [Fact]
    public void Newer_IsTheNewestThatSupportsAllHardware()
    {
        var candidates = Find(
            [
                Package("oem1.inf", "1.0.0.0", ids: $@"{DeviceId}, PCI\VEN_1234&DEV_0002"),
                Package("oem2.inf", "2.0.0.0", ids: $@"{DeviceId}, PCI\VEN_1234&DEV_0002"),
                Package("oem3.inf", "3.0.0.0"),
            ],
            present: [DeviceUsing("oem3.inf"), DeviceUsing(null, SecondId, @"PCI\VEN_1234&DEV_0002\3&1&1")]);

        var candidate = Assert.Single(candidates);
        Assert.Equal("oem1.inf", candidate.Package.PublishedName);
        Assert.Equal("oem2.inf", candidate.Newer!.PublishedName);
    }

    [Fact]
    public void ChosenByDefault_OnlyOlderDriverPackages()
    {
        var driver = new CleanupCandidate(Package("oem1.inf", "1.0.0.0"), CleanupReason.OlderVersion, null, []);
        var extension = driver with { Package = Extension("oem2.inf", "1.0.0.0", "01/01/2026") };

        Assert.True(driver.ChosenByDefault);
        Assert.False(driver.IsExtension);
        Assert.False((driver with { Reason = CleanupReason.NotConnectedOnly }).ChosenByDefault);
        Assert.False(extension.ChosenByDefault);
        Assert.True(extension.IsExtension);
    }

    [Theory]
    [InlineData("Printer", "{4d36e979-e325-11ce-bfc1-08002be10318}")]
    [InlineData("NetService", "{4d36e974-e325-11ce-bfc1-08002be10318}")]
    [InlineData("NetTrans", "{4d36e975-e325-11ce-bfc1-08002be10318}")]
    [InlineData("NetClient", "{4d36e973-e325-11ce-bfc1-08002be10318}")]
    [InlineData("SCSIAdapter", "{4d36e97b-e325-11ce-bfc1-08002be10318}")]
    [InlineData("HDC", "{4d36e96a-e325-11ce-bfc1-08002be10318}")]
    public void KeptClasses_AreNeverCandidates(string cls, string classGuid)
    {
        Assert.Empty(Find(
            [Package("oem1.inf", "1.0.0.0", cls: cls, classGuid: classGuid), Package("oem2.inf", "2.0.0.0", cls: cls, classGuid: classGuid)],
            notPresent: [DeviceUsing("oem1.inf")]));
    }

    [Fact]
    public void KeptClass_ByNameOnly_IsKept()
    {
        Assert.Empty(Find([
            Package("oem1.inf", "1.0.0.0", cls: "Printer", classGuid: null),
            Package("oem2.inf", "2.0.0.0", cls: "Printer", classGuid: null),
        ]));
    }

    [Fact]
    public void PackageWithoutDeviceIds_IsKept()
    {
        Assert.Empty(Find([Package("oem1.inf", "1.0.0.0", ids: ""), Package("oem2.inf", "2.0.0.0", ids: "")]));
    }

    [Fact]
    public void PackageWithoutParsableVersion_IsKept()
    {
        Assert.Empty(Find([Package("oem1.inf", "x.y"), Package("oem2.inf", "2.0.0.0")]));
    }

    [Fact]
    public void UsedOnlyByNotConnectedDevice_IsNotConnectedCandidate_WithItsDevices()
    {
        var phantom = DeviceUsing("oem1.inf");

        var candidate = Assert.Single(Find([Package("oem1.inf", "1.0.0.0")], notPresent: [phantom]));

        Assert.Equal(CleanupReason.NotConnectedOnly, candidate.Reason);
        Assert.Equal([phantom], candidate.NotConnectedDevices);
        Assert.Null(candidate.Newer);
    }

    [Fact]
    public void UsedByPresentAndNotConnectedDevice_IsKept()
    {
        Assert.Empty(Find(
            [Package("oem1.inf", "1.0.0.0")],
            present: [DeviceUsing("oem1.inf")],
            notPresent: [DeviceUsing("oem1.inf", instance: @"PCI\VEN_1234&DEV_0001\3&1&9")]));
    }

    [Fact]
    public void OlderVersion_UsedByNotConnectedDevice_IsNotConnectedCandidate()
    {
        // The device that is not connected still uses it, so it is uninstalled before the package goes.
        var candidates = Find([Package("oem1.inf", "1.0.0.0"), Package("oem2.inf", "2.0.0.0")], notPresent: [DeviceUsing("oem1.inf")]);

        Assert.Equal(CleanupReason.NotConnectedOnly, Assert.Single(candidates).Reason);
    }

    [Fact]
    public void OlderExtension_IsCandidate_WhenNewerMatchesEveryDevice()
    {
        var candidates = Find(
            [Extension("oem1.inf", "1.0.0.0", "01/01/2026"), Extension("oem2.inf", "2.0.0.0", "02/01/2026")],
            present: [DeviceUsing("oem9.inf")]);

        var candidate = Assert.Single(candidates);
        Assert.Equal("oem1.inf", candidate.Package.PublishedName);
        Assert.Equal("oem2.inf", candidate.Newer!.PublishedName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OlderExtension_AppliedToADevice_IsNeverListed(bool connected)
    {
        // Seen on a real PC: the newest extension was only staged, the older ones were applied to the devices.
        var device = DeviceUsing("oem9.inf") with
        {
            ExtensionConfigurations = [$@"OEM1.INF:{DeviceId},DeviceExtension_Install,01/01/2026,1.0.0.0"],
        };
        var packages = new[] { Extension("oem1.inf", "1.0.0.0", "01/01/2026"), Extension("oem2.inf", "2.0.0.0", "02/01/2026") };

        var candidates = connected ? Find(packages, present: [device]) : Find(packages, notPresent: [device]);

        Assert.Empty(candidates);
    }

    [Fact]
    public void OlderExtension_NotApplied_IsStillListed_WhenAnotherIsApplied()
    {
        var device = DeviceUsing("oem9.inf") with
        {
            ExtensionConfigurations = [$@"oem2.inf:{DeviceId},DeviceExtension_Install,02/01/2026,2.0.0.0"],
        };

        var candidate = Assert.Single(Find(
            [Extension("oem1.inf", "1.0.0.0", "01/01/2026"), Extension("oem2.inf", "2.0.0.0", "02/01/2026")],
            present: [device]));

        Assert.Equal("oem1.inf", candidate.Package.PublishedName);
        Assert.False(candidate.ChosenByDefault);
    }

    [Fact]
    public void OlderExtension_IsKept_WhenNewerDoesNotMatchOneOfItsDevices()
    {
        // The newer version dropped the second device: Windows still applies the older one to it.
        var candidates = Find(
            [
                Extension("oem1.inf", "1.0.0.0", "01/01/2026", ids: $@"{DeviceId}, PCI\VEN_1234&DEV_0002"),
                Extension("oem2.inf", "2.0.0.0", "02/01/2026"),
            ],
            present: [DeviceUsing("oem9.inf")],
            notPresent: [DeviceUsing("oem9.inf", id: @"PCI\VEN_1234&DEV_0002", instance: @"PCI\VEN_1234&DEV_0002\3&1&0")]);

        Assert.Empty(candidates);
    }

    [Fact]
    public void Extension_NewerByDate_WinsOverHigherVersion()
    {
        // Microsoft Learn: PnP picks the extension INF with the latest DriverVer date first, then the version.
        var candidates = Find(
            [Extension("oem1.inf", "9.0.0.0", "01/01/2026"), Extension("oem2.inf", "1.0.0.0", "02/01/2026")],
            present: [DeviceUsing("oem9.inf")]);

        Assert.Equal("oem1.inf", Assert.Single(candidates).Package.PublishedName);
    }

    [Fact]
    public void Extension_OtherExtensionId_IsNotNewer()
    {
        Assert.Empty(Find([
            Extension("oem1.inf", "1.0.0.0", "01/01/2026"),
            Extension("oem2.inf", "2.0.0.0", "02/01/2026", extensionId: "{11111111-2222-3333-4444-555555555555}"),
        ]));
    }

    [Fact]
    public void Extension_MatchesCompatibleIds()
    {
        var device = DeviceUsing("oem9.inf", id: @"PCI\VEN_1234&DEV_0003") with { CompatibleIds = [@"PCI\CC_0200"] };

        var candidates = Find(
            [Extension("oem1.inf", "1.0.0.0", "01/01/2026", ids: @"PCI\CC_0200"), Extension("oem2.inf", "2.0.0.0", "02/01/2026", ids: DeviceId)],
            present: [device]);

        Assert.Empty(candidates);
    }

    [Fact]
    public void Candidates_AreSortedByNameThenVersion()
    {
        var candidates = Find([
            Package("oem5.inf", "2.0.0.0", original: "b.inf"),
            Package("oem6.inf", "3.0.0.0", original: "b.inf"),
            Package("oem3.inf", "1.0.0.0", original: "b.inf"),
            Package("oem4.inf", "1.0.0.0", original: "a.inf"),
            Package("oem7.inf", "2.0.0.0", original: "a.inf"),
        ]);

        Assert.Equal(["oem4.inf", "oem3.inf", "oem5.inf"], candidates.Select(c => c.Package.PublishedName));
    }

    [Fact]
    public void TotalSize_CountsUnknownAsZero()
    {
        var candidates = Find([
            Package("oem1.inf", "1.0.0.0", size: 300),
            Package("oem2.inf", "2.0.0.0", size: null),
            Package("oem3.inf", "3.0.0.0"),
        ]);

        Assert.Equal(300, StoreCleanup.TotalSize(candidates));
    }

    [Theory]
    [InlineData(0L, "0 KB")]
    [InlineData(1L, "1 KB")]
    [InlineData(1048575L, "1024 KB")]
    [InlineData(1048576L, "1.0 MB")]
    [InlineData(13107200L, "12.5 MB")]
    [InlineData(1288490189L, "1.2 GB")]
    public void FormatSize_UsesKbMbGb(long bytes, string expected)
    {
        Assert.Equal(expected, StoreCleanup.FormatSize(bytes, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(1L, "1 КБ")]
    [InlineData(13107200L, "12,5 МБ")]
    [InlineData(1288490189L, "1,2 ГБ")]
    public void FormatSize_InRussian(long bytes, string expected)
    {
        Assert.Equal(expected, StoreCleanup.FormatSize(bytes, System.Globalization.CultureInfo.GetCultureInfo("ru-RU"), "ru"));
    }

    [Fact]
    public void SameAs_ComparesNameVersionDateAndReason()
    {
        var older = Package("oem1.inf", "1.0.0.0");
        var a = new CleanupCandidate(older, CleanupReason.OlderVersion, null, []);

        Assert.True(a.SameAs(a with { Newer = Package("oem2.inf", "2.0.0.0") }));
        Assert.False(a.SameAs(a with { Reason = CleanupReason.NotConnectedOnly }));
        Assert.False(a.SameAs(a with { Package = Package("oem1.inf", "1.0.0.1") }));
        Assert.False(a.SameAs(a with { Package = Package("oem1.inf", "1.0.0.0", original: "other.inf") }));
    }

    private static StorePackage Extension(string published, string version, string date, string extensionId = ExtensionA, string ids = DeviceId) =>
        Package(published, version, date, original: "contoso_ext.inf", cls: "Extension", classGuid: ExtensionClass, extensionId: extensionId, ids: ids);
}
