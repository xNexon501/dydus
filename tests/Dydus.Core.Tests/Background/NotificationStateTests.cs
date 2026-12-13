using System.Text.Json;
using Dydus.Core.Background;
using Dydus.Core.Settings;

namespace Dydus.Core.Tests.Background;

public class NotificationStateTests
{
    private static readonly FoundUpdate _wifi = new(FoundKind.Driver, "PCI\\WIFI\\1", "Wi-Fi", "23.40.0.4");
    private static readonly FoundUpdate _audio = new(FoundKind.Driver, "HDAUDIO\\X\\1", "Audio", "6.0.9.1");
    private static readonly FoundUpdate _gpu = new(FoundKind.GraphicsCard, "PCI\\VEN_10DE\\1", "RTX 4070", "591.44");

    [Fact]
    public void Plan_SplitsDriversAndGraphicsCards()
    {
        var plan = NotificationState.Default.Plan([_wifi, _gpu, _audio], []);

        Assert.Equal([_wifi, _audio], plan.Drivers);
        Assert.Equal([_gpu], plan.GraphicsCards);
        Assert.False(plan.IsEmpty);
    }

    [Fact]
    public void Plan_HidesSkippedVersions_ButNotNewerOnes()
    {
        var state = NotificationState.Default.Skip([_wifi, _gpu]);

        Assert.True(state.Plan([_wifi, _gpu], []).IsEmpty);
        var newer = _wifi with { Version = "23.50.0.1" };
        Assert.Equal([newer], state.Plan([newer], []).Drivers);
    }

    [Fact]
    public void Plan_HidesIgnoredDevices_AnyVersion_DeviceIdWithoutCase()
    {
        var state = NotificationState.Default.Ignore(_gpu);

        var plan = state.Plan([_gpu with { Version = "600.1", DeviceInstanceId = "pci\\ven_10de\\1" }, _wifi], []);

        Assert.Empty(plan.GraphicsCards);
        Assert.Equal([_wifi], plan.Drivers);
    }

    [Fact]
    public void Plan_AlsoHidesWhatTheAppIgnores()
    {
        var plan = NotificationState.Default.Plan(
            [_wifi, _audio],
            [new IgnoredUpdate(_wifi.DeviceInstanceId, "Wi-Fi", null), new IgnoredUpdate(_audio.DeviceInstanceId, "Audio", "1.0")]);

        Assert.Equal([_audio], plan.Drivers);
    }

    [Fact]
    public void Ignore_ReplacesTheDevicesSkippedVersions_AndStopIgnoringUndoes()
    {
        var state = NotificationState.Default.Skip([_wifi]).Ignore(_wifi);

        var rule = Assert.Single(state.Rules);
        Assert.Null(rule.Version);
        Assert.Empty(state.StopIgnoring(rule).Rules);
    }

    [Fact]
    public void Skip_Twice_AddsOneRule()
    {
        var state = NotificationState.Default.Skip([_wifi]).Skip([_wifi]);

        Assert.Single(state.Rules);
    }

    [Fact]
    public void RoundTrip()
    {
        var state = NotificationState.Default.Skip([_wifi]).Ignore(_gpu with { DeviceName = "Zażółć \"GPU\"" }) with { Found = [_wifi, _gpu] };

        var back = NotificationState.Deserialize(state.Serialize());

        Assert.Equal(state.Rules, back.Rules);
        Assert.Equal(state.Found, back.Found);
        Assert.Contains("\"GraphicsCard\"", state.Serialize(), StringComparison.Ordinal);
        Assert.Contains("Zażółć", state.Serialize(), StringComparison.Ordinal);
    }

    [Fact]
    public void NotifiesRelease_WhileNewer_UntilSkippedOrOff()
    {
        var running = new AppVersion(0, 2, 0, []);
        var latest = new AppVersion(0, 3, 0, []);
        var state = NotificationState.Default;

        Assert.True(state.NotifiesRelease(latest, running));
        Assert.False(state.NotifiesRelease(running, running));
        Assert.False(state.NotifiesRelease(new AppVersion(0, 1, 9, []), running));

        var skipped = state.SkipRelease(latest);
        Assert.False(skipped.NotifiesRelease(latest, running));
        Assert.True(skipped.NotifiesRelease(new AppVersion(0, 3, 1, []), running));

        var off = state with { ReleaseNotificationsOff = true };
        Assert.False(off.NotifiesRelease(new AppVersion(9, 0, 0, []), running));
    }

    [Fact]
    public void RoundTrip_ReleaseChoices()
    {
        var state = NotificationState.Default.SkipRelease(new AppVersion(1, 2, 3, [])) with { ReleaseNotificationsOff = true };

        var back = NotificationState.Deserialize(state.Serialize());

        Assert.Equal("1.2.3", back.SkippedRelease);
        Assert.True(back.ReleaseNotificationsOff);
    }

    [Fact]
    public void Deserialize_WithoutReleaseChoices_Defaults()
    {
        var state = NotificationState.Deserialize("""{"schemaVersion":1,"rules":[],"found":[]}""");

        Assert.Null(state.SkippedRelease);
        Assert.False(state.ReleaseNotificationsOff);
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"rules":[],"found":[],"skippedRelease":"next"}""")]
    [InlineData("""{"schemaVersion":2,"rules":[],"found":[]}""")]
    [InlineData("""{"schemaVersion":1,"found":[]}""")]
    [InlineData("""{"schemaVersion":1,"rules":[],"found":[null]}""")]
    [InlineData("""{"schemaVersion":1,"rules":[{"deviceInstanceId":"","deviceName":"X"}],"found":[]}""")]
    [InlineData("""{"schemaVersion":1,"rules":[],"found":[{"kind":"Driver","deviceInstanceId":"A","deviceName":"X","version":""}]}""")]
    [InlineData("""{"schemaVersion":1,"rules":[],"found":[{"kind":"Driver","deviceInstanceId":"A","deviceName":"X"}]}""")]
    public void Deserialize_InvalidValues_Throws(string json) =>
        Assert.ThrowsAny<Exception>(() => NotificationState.Deserialize(json));

    [Fact]
    public void Deserialize_UnknownKind_Throws() =>
        Assert.Throws<JsonException>(() => NotificationState.Deserialize(
            """{"schemaVersion":1,"rules":[],"found":[{"kind":"bios","deviceInstanceId":"A","deviceName":"X","version":"1"}]}"""));

    [Fact]
    public void HowTheLastCheckWent_IsKept_AndMissingInOlderFiles()
    {
        var saved = NotificationState.Deserialize((NotificationState.Default with { Offline = true, Incomplete = true }).Serialize());
        Assert.True(saved is { Offline: true, Incomplete: true });

        var older = NotificationState.Deserialize("""{"schemaVersion":1,"rules":[],"found":[]}""");
        Assert.True(older is { Offline: false, Incomplete: false });
    }

    [Fact]
    public void LoadAndSave()
    {
        string dir = Path.Combine(Path.GetTempPath(), "dydus-tests-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "background", "notifications.json");
        try
        {
            Assert.Same(NotificationState.Default, NotificationState.Load(path));

            var state = NotificationState.Default.Skip([_audio]);
            state.Save(path);

            Assert.Equal(state.Rules, NotificationState.Load(path).Rules);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Load_TooLarge_Throws()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, new string(' ', (int)NotificationState.MaxFileBytes + 1));

            Assert.Throws<InvalidDataException>(() => NotificationState.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
