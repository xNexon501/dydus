using Dydus.Core.Hardware;

namespace Dydus.Core.Tests.Hardware;

public class SoftwareComponentsTests
{
    private static readonly Device _audio = new() { InstanceId = @"HDAUDIO\A\1", HardwareIds = [@"HDAUDIO\FUNC_01&VEN_10EC"] };
    private static readonly Device _component = Component(@"SWD\A\1", _audio.InstanceId);

    private static Device Component(string id, string? parent) =>
        new() { InstanceId = id, ParentInstanceId = parent, HardwareIds = [@"SWC\VEN_10EC&AID_0001"] };

    private static Device? Owner(Device device, params Device[] all) =>
        SoftwareComponents.Owner(device, id => all.FirstOrDefault(d => d.InstanceId == id));

    [Fact]
    public void Owner_IsTheFirstDeviceThatIsNoComponent()
    {
        var inner = Component(@"SWD\A\2", _component.InstanceId);

        Assert.Same(_audio, Owner(_component, _audio, _component));
        Assert.Same(_audio, Owner(inner, _audio, _component, inner));
    }

    [Fact]
    public void Owner_Unknown_IsNull()
    {
        Assert.Null(Owner(_component));
        Assert.Null(Owner(Component(@"SWD\A\3", null), _audio));

        // A damaged dump: two components that name each other as parent.
        var a = Component("A", "B");
        Assert.Null(Owner(a, a, Component("B", "A")));
    }
}
