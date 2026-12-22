using Dydus.Core.Background;

namespace Dydus.Core.Tests.Background;

public class NotificationActionTests
{
    private static readonly FoundUpdate _card = new(FoundKind.GraphicsCard, "PCI\\VEN_10DE&DEV_2786\\4&1&0&0008", "RTX 4070", "591.44");

    private static Dictionary<string, string> Dict(NotificationAction action) =>
        action.Arguments.ToDictionary(a => a.Key, a => a.Value);

    private static Dictionary<string, string> Dict(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value);

    public static TheoryData<NotificationAction> Actions => new(
        new NotificationAction(NotificationActionKind.InstallDrivers),
        new NotificationAction(NotificationActionKind.SkipDrivers),
        NotificationAction.InstallGraphicsCard(_card),
        NotificationAction.SkipGraphicsCard(_card),
        NotificationAction.IgnoreGraphicsCard(_card),
        new NotificationAction(NotificationActionKind.UpdateApp),
        new NotificationAction(NotificationActionKind.SkipRelease, Release: new AppVersion(1, 2, 3, [])),
        new NotificationAction(NotificationActionKind.NeverNotifyRelease));

    [Theory]
    [MemberData(nameof(Actions))]
    public void Arguments_ParseBack(NotificationAction action) =>
        Assert.Equal(action, NotificationAction.Parse(Dict(action)));

    [Fact]
    public void Parse_ReleaseNotificationOfAnOlderVersion_StillWorks() =>
        Assert.Equal(new NotificationAction(NotificationActionKind.UpdateApp), NotificationAction.Parse(Dict(("action", "open-release"))));

    [Fact]
    public void Arguments_OnlySafeCharacters()
    {
        // Windows percent-encodes ';' and '=' inside values; nothing in ours needs it.
        foreach (var action in Actions.Select(a => a.Data))
        {
            Assert.All(action.Arguments, a => Assert.Matches("^[a-z0-9.-]+$", a.Value));
        }
    }

    [Fact]
    public void Parse_RefusesUnknownOrIncomplete()
    {
        Assert.Null(NotificationAction.Parse(Dict()));
        Assert.Null(NotificationAction.Parse(Dict(("action", "format-disk"))));
        Assert.Null(NotificationAction.Parse(Dict(("action", "Install-Drivers"))));
        Assert.Null(NotificationAction.Parse(Dict(("action", "skip-graphics-card"))));
        Assert.Null(NotificationAction.Parse(Dict(("action", "skip-graphics-card"), ("device", "PCI\\VEN_10DE"))));
        Assert.Null(NotificationAction.Parse(Dict(("action", "skip-graphics-card"), ("device", "0123456789ABCDEF"))));
        Assert.Null(NotificationAction.Parse(Dict(("action", "skip-graphics-card"), ("device", "0123456789abcde"))));
        Assert.Null(NotificationAction.Parse(Dict(("action", "skip-release"))));
        Assert.Null(NotificationAction.Parse(Dict(("action", "skip-release"), ("version", "latest"))));
        Assert.Null(NotificationAction.Parse(Dict(("action", "skip-release"), ("version", "1.0.0-beta.1"))));
    }

    [Fact]
    public void DeviceKey_SixteenHexDigits_SameForAnyCase()
    {
        string key = NotificationAction.DeviceKey(_card.DeviceInstanceId);

        Assert.Matches("^[0-9a-f]{16}$", key);
        Assert.Equal(key, NotificationAction.DeviceKey(_card.DeviceInstanceId.ToLowerInvariant()));
        Assert.NotEqual(key, NotificationAction.DeviceKey(_card.DeviceInstanceId + "1"));
    }

    [Fact]
    public void GraphicsCardTag_ShortAndPerCard()
    {
        string tag = NotificationAction.GraphicsCardTag(_card);

        Assert.StartsWith("gpu-", tag, StringComparison.Ordinal);
        Assert.True(tag.Length <= 64);
        Assert.NotEqual(tag, NotificationAction.GraphicsCardTag(_card with { DeviceInstanceId = "PCI\\OTHER\\1" }));
    }

    [Fact]
    public void CardIn_FindsTheCardOfTheFoundList_NotADriverWithTheSameDevice()
    {
        var action = NotificationAction.SkipGraphicsCard(_card);
        var driver = new FoundUpdate(FoundKind.Driver, _card.DeviceInstanceId, "Same device", "1.0");

        Assert.Same(_card, action.CardIn([driver, _card]));
        Assert.Null(action.CardIn([driver]));
        Assert.Null(new NotificationAction(NotificationActionKind.SkipDrivers).CardIn([_card]));
    }
}
