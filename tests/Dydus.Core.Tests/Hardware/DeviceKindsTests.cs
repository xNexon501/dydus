using Dydus.Core.Hardware;

namespace Dydus.Core.Tests.Hardware;

public class DeviceKindsTests
{
    [Theory]
    [InlineData("4d36e972-e325-11ce-bfc1-08002be10318", DeviceKind.Network)]
    [InlineData("4D36E96C-E325-11CE-BFC1-08002BE10318", DeviceKind.Audio)]
    [InlineData("e2f84ce7-8efa-411c-aa69-97454ca4cb57", DeviceKind.Extension)]
    [InlineData("5c4c3332-344d-483c-8739-259e934c9cc8", DeviceKind.Component)]
    [InlineData("a73c93f1-9727-4d1d-ace1-0e333ba4e7db", DeviceKind.Other)]
    public void Of_SetupClass(string setupClass, DeviceKind kind) => Assert.Equal(kind, DeviceKinds.Of(new Guid(setupClass)));

    [Fact]
    public void Of_NoClass_IsOther() => Assert.Equal(DeviceKind.Other, DeviceKinds.Of(null));
}
