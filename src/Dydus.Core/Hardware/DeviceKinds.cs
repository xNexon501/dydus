namespace Dydus.Core.Hardware;

/// <summary>What a device is, in the words of somebody who does not know setup classes.</summary>
public enum DeviceKind
{
    /// <summary>No kind that says anything (an own class of a maker, or none).</summary>
    Other,
    Network,
    Bluetooth,
    Graphics,
    Audio,
    Storage,
    Usb,

    /// <summary>The "System" class: chipset parts, buses, management engines.</summary>
    System,
    Camera,

    /// <summary>The "Image" class: scanners, and cameras from before the camera class existed.</summary>
    Scanner,

    /// <summary>Keyboards, mice and other HID devices.</summary>
    Input,
    Monitor,
    Biometric,
    Firmware,
    Processor,
    Ports,

    /// <summary>A program that belongs to another device's driver.</summary>
    Component,

    /// <summary>Settings added to another device's driver (an extension INF).</summary>
    Extension,
}

/// <summary>The kind of a device or a driver package from its setup class.</summary>
public static class DeviceKinds
{
    /// <summary>
    /// GUIDs from Microsoft Learn, "System-Defined Device Setup Classes Available to Vendors". WHY by GUID and not by
    /// the class name in the INF: Windows goes by the GUID, and the name's spelling differs between makers.
    /// </summary>
    private static readonly Dictionary<Guid, DeviceKind> _kinds = new()
    {
        [new("4d36e972-e325-11ce-bfc1-08002be10318")] = DeviceKind.Network,
        [new("e0cbf06c-cd8b-4647-bb8a-263b43f0f974")] = DeviceKind.Bluetooth,
        [new("4d36e968-e325-11ce-bfc1-08002be10318")] = DeviceKind.Graphics,
        [new("4d36e96c-e325-11ce-bfc1-08002be10318")] = DeviceKind.Audio,
        [new("5989fce8-9cd0-467d-8a6a-5419e31529d4")] = DeviceKind.Audio,
        [new("4d36e96a-e325-11ce-bfc1-08002be10318")] = DeviceKind.Storage,
        [new("4d36e97b-e325-11ce-bfc1-08002be10318")] = DeviceKind.Storage,
        [new("4d36e967-e325-11ce-bfc1-08002be10318")] = DeviceKind.Storage,
        [new("36fc9e60-c465-11cf-8056-444553540000")] = DeviceKind.Usb,
        [new("88bae032-5a81-49f0-bc3d-a4ff138216d6")] = DeviceKind.Usb,
        [new("4d36e97d-e325-11ce-bfc1-08002be10318")] = DeviceKind.System,
        [new("ca3e7ab9-b4c3-4ae6-8251-579ef933890f")] = DeviceKind.Camera,
        [new("6bdd1fc6-810f-11d0-bec7-08002be2092f")] = DeviceKind.Scanner,
        [new("4d36e96b-e325-11ce-bfc1-08002be10318")] = DeviceKind.Input,
        [new("4d36e96f-e325-11ce-bfc1-08002be10318")] = DeviceKind.Input,
        [new("745a17a0-74d3-11d0-b6fe-00a0c90f57da")] = DeviceKind.Input,
        [new("4d36e96e-e325-11ce-bfc1-08002be10318")] = DeviceKind.Monitor,
        [new("53d29ef7-377c-4d14-864b-eb3a85769359")] = DeviceKind.Biometric,
        [new("f2e7dd72-6468-4e36-b6f1-6488f42c1b52")] = DeviceKind.Firmware,
        [new("50127dc3-0f36-415e-a6cc-4cb3be910b65")] = DeviceKind.Processor,
        [new("4d36e978-e325-11ce-bfc1-08002be10318")] = DeviceKind.Ports,
        [new("5c4c3332-344d-483c-8739-259e934c9cc8")] = DeviceKind.Component,
        [new("e2f84ce7-8efa-411c-aa69-97454ca4cb57")] = DeviceKind.Extension,
    };

    public static DeviceKind Of(Guid? setupClass) =>
        setupClass is { } guid ? _kinds.GetValueOrDefault(guid, DeviceKind.Other) : DeviceKind.Other;
}
