using System.Buffers.Binary;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Microsoft.Win32;

namespace Dydus.Windows;

/// <summary>Reads and writes the values of a <see cref="GpuSetting"/>. Writing needs an elevated process.</summary>
public static class GpuSettingStore
{
    /// <param name="device">The card, or its audio device for <see cref="GpuSettingPlace.AudioDriver"/>.</param>
    /// <returns>Null when the value is not there.</returns>
    /// <exception cref="InvalidDataException">
    /// The value is stored in another form than expected. WHY not just overwritten: an undo could not put it back.
    /// </exception>
    /// <exception cref="IOException">The audio device has no driver key (it is gone, or has no driver), or NVIDIA's tool failed.</exception>
    public static uint? Read(GpuSetting setting, GpuSettingValue value, Device device)
    {
        ArgumentNullException.ThrowIfNull(setting);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(device);
        if (setting.Place == GpuSettingPlace.NvidiaTool)
        {
            return AnselTool.IsOn(device) ? 1u : 0u;
        }

        using var parent = OpenParent(setting, device.InstanceId, writable: false);
        using var key = parent.OpenSubKey(setting.Key);
        return Decode(value, key?.GetValue(value.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), key?.GetValueNames().Contains(value.Name, StringComparer.OrdinalIgnoreCase) == true ? key.GetValueKind(value.Name) : null);
    }

    /// <summary>
    /// What the driver's maker has for the value, to put back a change made outside DYDUŚ: no value for a PC-wide setting
    /// (MPO, the DLSS indicator), on for NVIDIA's tool (Ansel), and for HDMI audio what the device's own INF writes.
    /// </summary>
    /// <exception cref="IOException">The audio device has no driver, or its INF can't be read.</exception>
    /// <exception cref="InvalidDataException">The INF sets the value in a form not read, or to more than one value.</exception>
    public static uint? MakerValue(GpuSetting setting, GpuSettingValue value, Device device)
    {
        ArgumentNullException.ThrowIfNull(setting);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(device);
        switch (setting.Place)
        {
            case GpuSettingPlace.Machine:
                return null;
            case GpuSettingPlace.NvidiaTool:
                return 1;
        }

        // WHY only the file name: Windows keeps the INFs of installed drivers in its INF folder, and a path from elsewhere
        // must not decide which file is read.
        string name = Path.GetFileName(device.Driver?.InfPath ?? throw new IOException("the HDMI audio device has no driver"));
        string path = Path.Combine(DriverStore.InfFolder, name);
        try
        {
            return MakerValues.PowerSetting(Dydus.Core.Inf.InfFile.Load(path), value.Name);
        }
        catch (Dydus.Core.Inf.InfFormatException ex)
        {
            throw new InvalidDataException($"the audio driver's INF {name} can't be read: {ex.Message}", ex);
        }
    }

    /// <summary>Writes the value, or deletes it when <paramref name="data"/> is null.</summary>
    /// <exception cref="IOException">See <see cref="Read"/>.</exception>
    /// <exception cref="UnauthorizedAccessException">The process may not write there.</exception>
    public static void Write(GpuSetting setting, GpuSettingValue value, Device device, uint? data)
    {
        ArgumentNullException.ThrowIfNull(setting);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(device);
        if (setting.Place == GpuSettingPlace.NvidiaTool)
        {
            AnselTool.Set(device, on: data != 0);
            return;
        }

        using var parent = OpenParent(setting, device.InstanceId, writable: true);
        if (data is not { } number)
        {
            using var existing = parent.OpenSubKey(setting.Key, writable: true);
            existing?.DeleteValue(value.Name, throwOnMissingValue: false);
            return;
        }

        using var key = parent.CreateSubKey(setting.Key);
        if (value.Binary)
        {
            byte[] bytes = new byte[sizeof(uint)];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, number);
            key.SetValue(value.Name, bytes, RegistryValueKind.Binary);
        }
        else
        {
            key.SetValue(value.Name, unchecked((int)number), RegistryValueKind.DWord);
        }
    }

    /// <summary>The start type of a service (2 automatic, 3 manual, 4 disabled), or null when it is not there.</summary>
    public static int? ServiceStart(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        return key?.GetValue("Start") is int start ? start : null;
    }

    /// <param name="kind">Null when the value is not there.</param>
    internal static uint? Decode(GpuSettingValue value, object? data, RegistryValueKind? kind) => (kind, data) switch
    {
        (null, _) => null,
        (RegistryValueKind.Binary, byte[] { Length: sizeof(uint) } bytes) when value.Binary => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        (RegistryValueKind.DWord, int number) when !value.Binary => unchecked((uint)number),
        _ => throw new InvalidDataException($"the registry value {value.Name} has an unexpected form ({kind}), so it was left alone"),
    };

    private static RegistryKey OpenParent(GpuSetting setting, string deviceId, bool writable) => setting.Place switch
    {
        // WHY the 64-bit view by name: a 32-bit process would read and write another key.
        GpuSettingPlace.Machine => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64),
        _ => DriverKey.Open(deviceId, writable) ?? throw new IOException("the HDMI audio device has no driver settings (it is not there, or has no driver)"),
    };
}
