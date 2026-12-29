using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Core.Tests.Settings;

public class AppSettingsTests
{
    private static DeviceUpdateCheck Check(string id, UpdateStatus status = UpdateStatus.UpdateAvailable, string version = "2.0.0.0")
    {
        var device = new Device { InstanceId = id, FriendlyName = id, HardwareIds = [id] };
        var candidate = new DriverCandidate { Source = "Test", Id = "1", Title = "X", Version = DriverVersion.ParseOrNull(version)!.Value, Date = new DateOnly(2026, 1, 1) };
        var offer = status == UpdateStatus.UpdateAvailable ? new DriverOffer(candidate, id, 0) : null;
        return new DeviceUpdateCheck(device, status, offer, false, []);
    }

    [Fact]
    public void IgnoreRuleFor_WholeDevice_MatchesAnyVersionCaseInsensitive()
    {
        var settings = AppSettings.Default.Ignore(new IgnoredUpdate("PCI\\X\\1", "X", null));

        Assert.NotNull(settings.IgnoreRuleFor(Check("pci\\x\\1")));
        Assert.NotNull(settings.IgnoreRuleFor(Check("PCI\\X\\1", version: "3.0.0.0")));
        Assert.Null(settings.IgnoreRuleFor(Check("PCI\\X\\2")));
    }

    /// <summary>An ignored driver version must not hide an add-on that happens to have the same version.</summary>
    [Fact]
    public void IgnoreRuleFor_MissingAddon_OnlyARuleForTheWholeDevice()
    {
        var check = Check("PCI\\A\\1");
        check = check with { MissingAddons = [check.Best!] };

        Assert.Null(AppSettings.Default.Ignore(new IgnoredUpdate("PCI\\A\\1", "A", "2.0.0.0")).IgnoreRuleFor(check));
        Assert.NotNull(AppSettings.Default.Ignore(new IgnoredUpdate("PCI\\A\\1", "A", null)).IgnoreRuleFor(check));
    }

    [Fact]
    public void IgnoreRuleFor_Version_OnlyThatVersion()
    {
        var settings = AppSettings.Default.Ignore(new IgnoredUpdate("PCI\\X\\1", "X", "2.0.0.0"));

        Assert.NotNull(settings.IgnoreRuleFor(Check("PCI\\X\\1")));
        Assert.Null(settings.IgnoreRuleFor(Check("PCI\\X\\1", version: "2.0.0.1")));
    }

    [Fact]
    public void IgnoreRuleFor_OnlyUpdates()
    {
        var settings = AppSettings.Default.Ignore(new IgnoredUpdate("PCI\\X\\1", "X", null));

        Assert.Null(settings.IgnoreRuleFor(Check("PCI\\X\\1", UpdateStatus.UpToDate)));
        Assert.Null(settings.IgnoreRuleFor(Check("PCI\\X\\1", UpdateStatus.NotFound)));
    }

    [Fact]
    public void Ignore_WholeDeviceReplacesVersionRules_AndVersionRuleUnderDeviceRuleIsDropped()
    {
        var settings = AppSettings.Default
            .Ignore(new IgnoredUpdate("PCI\\X\\1", "X", "2.0.0.0"))
            .Ignore(new IgnoredUpdate("PCI\\Y\\1", "Y", "1.0.0.0"))
            .Ignore(new IgnoredUpdate("pci\\x\\1", "X", null));

        Assert.Equal([new IgnoredUpdate("PCI\\Y\\1", "Y", "1.0.0.0"), new IgnoredUpdate("pci\\x\\1", "X", null)], settings.Ignored);
        Assert.Same(settings, settings.Ignore(new IgnoredUpdate("PCI\\X\\1", "X", "3.0.0.0")));
        Assert.Same(settings, settings.Ignore(new IgnoredUpdate("PCI\\Y\\1", "Y", "1.0.0.0")));
    }

    [Fact]
    public void StopIgnoring_RemovesOnlyThatRule()
    {
        var settings = AppSettings.Default
            .Ignore(new IgnoredUpdate("PCI\\X\\1", "X", "2.0.0.0"))
            .Ignore(new IgnoredUpdate("PCI\\X\\1", "X", "3.0.0.0"));

        var after = settings.StopIgnoring(new IgnoredUpdate("PCI\\X\\1", "X", "2.0.0.0"));

        Assert.Equal([new IgnoredUpdate("PCI\\X\\1", "X", "3.0.0.0")], after.Ignored);
    }

    [Fact]
    public void RoundTrip_KeepsEverything()
    {
        var settings = AppSettings.Default with { Language = UiLanguage.Polish, SelectStorageDrivers = true, NvidiaChannel = GpuChannel.Studio, AmdChannel = GpuChannel.Optional, BackgroundOfferAnswered = true, InstallOfferAnswered = true, UpdatingTo = "0.7.3", ClosedRelease = "0.7.2" };
        settings = settings.Ignore(new IgnoredUpdate("PCI\\X\\1", "Zażółć \"X\"", null)).Ignore(new IgnoredUpdate("PCI\\Y\\1", "Y", "1.0.0.0"));

        string json = settings.Serialize();
        var back = AppSettings.Deserialize(json);

        Assert.Equal(settings.Language, back.Language);
        Assert.True(back.SelectStorageDrivers);
        Assert.Equal(settings.Ignored, back.Ignored);
        Assert.Equal(GpuChannel.Studio, back.NvidiaChannel);
        Assert.Equal(GpuChannel.Optional, back.AmdChannel);
        Assert.True(back.BackgroundOfferAnswered);
        Assert.True(back.InstallOfferAnswered);
        Assert.Equal("0.7.3", back.UpdatingTo);
        Assert.Equal("0.7.2", back.ClosedRelease);
        Assert.Contains("\"language\": \"Polish\"", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"schemaVersion\": 2, \"language\": \"Windows\", \"selectStorageDrivers\": false, \"ignored\": []}")]
    [InlineData("{\"schemaVersion\": 1, \"language\": \"Windows\", \"selectStorageDrivers\": false}")]
    [InlineData("{\"schemaVersion\": 1, \"language\": \"Windows\", \"selectStorageDrivers\": false, \"ignored\": [{\"deviceName\": \"X\"}]}")]
    [InlineData("{\"schemaVersion\": 1, \"language\": \"Windows\", \"selectStorageDrivers\": false, \"ignored\": [], \"nvidiaChannel\": \"Recommended\"}")]
    [InlineData("{\"schemaVersion\": 1, \"language\": \"Windows\", \"selectStorageDrivers\": false, \"ignored\": [], \"amdChannel\": \"Studio\"}")]
    [InlineData("null")]
    public void Deserialize_RejectsInvalidFiles(string json)
    {
        Assert.Throws<InvalidDataException>(() => AppSettings.Deserialize(json));
    }

    [Fact]
    public void AFileFromBeforeTheGpuChannels_GetsTheDefaultChannels()
    {
        var settings = AppSettings.Deserialize("{\"schemaVersion\": 1, \"language\": \"Windows\", \"selectStorageDrivers\": false, \"ignored\": []}");

        Assert.Equal(GpuChannel.GameReady, settings.NvidiaChannel);
        Assert.Equal(GpuChannel.Recommended, settings.AmdChannel);
        Assert.False(settings.BackgroundOfferAnswered);
        Assert.False(settings.InstallOfferAnswered);
        Assert.Null(settings.UpdatingTo);
        Assert.Null(settings.ClosedRelease);
    }

    /// <summary>A language added later must not change what the files people already have mean.</summary>
    [Theory]
    [InlineData("\"Windows\"", UiLanguage.Windows)]
    [InlineData("\"English\"", UiLanguage.English)]
    [InlineData("\"Polish\"", UiLanguage.Polish)]
    [InlineData("\"Russian\"", UiLanguage.Russian)]
    [InlineData("0", UiLanguage.Windows)]
    [InlineData("1", UiLanguage.English)]
    [InlineData("2", UiLanguage.Polish)]
    [InlineData("3", UiLanguage.Russian)]
    public void Language_ByNameAndByNumber(string saved, UiLanguage expected)
    {
        var settings = AppSettings.Deserialize($$"""{"schemaVersion": 1, "language": {{saved}}, "selectStorageDrivers": false, "ignored": []}""");

        Assert.Equal(expected, settings.Language);
        Assert.Equal(expected, AppSettings.Deserialize(settings.Serialize()).Language);
    }

    /// <summary>Chosen in a newer DYDUŚ that shares the file: only the language is not known, the rest still counts.</summary>
    [Theory]
    [InlineData("\"Klingon\"")]
    [InlineData("7")]
    [InlineData("\"99\"")]
    public void Language_ThisVersionDoesNotKnow_KeepsTheOtherSettings(string saved)
    {
        var settings = AppSettings.Deserialize($$"""{"schemaVersion": 1, "language": {{saved}}, "selectStorageDrivers": true, "ignored": [{"deviceInstanceId": "A", "deviceName": "B"}]}""");

        Assert.Equal(UiLanguage.Windows, settings.Language);
        Assert.True(settings.SelectStorageDrivers);
        Assert.Single(settings.Ignored);
    }

    [Theory]
    [InlineData(UiLanguage.Windows, "pl-PL", UiLanguage.Polish)]
    [InlineData(UiLanguage.Windows, "ru-RU", UiLanguage.Russian)]
    [InlineData(UiLanguage.Windows, "en-US", UiLanguage.English)]
    [InlineData(UiLanguage.Windows, "uk-UA", UiLanguage.English)]
    [InlineData(UiLanguage.English, "ru-RU", UiLanguage.English)]
    [InlineData(UiLanguage.Russian, "en-US", UiLanguage.Russian)]
    public void Shown_WindowsLanguageDecidesOnlyForWindows(UiLanguage setting, string windows, UiLanguage expected) =>
        Assert.Equal(expected, setting.Shown(CultureInfo.GetCultureInfo(windows)));

    [Fact]
    public void Load_MissingFile_GivesDefaults()
    {
        Assert.Same(AppSettings.Default, AppSettings.Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "settings.json")));
    }
}
