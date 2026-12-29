using System.ComponentModel;
using System.Runtime.InteropServices;
using Dydus.Core.Hardware;
using global::Windows.Win32;
using global::Windows.Win32.Devices.DeviceAndDriverInstallation;
using global::Windows.Win32.Devices.Properties;
using global::Windows.Win32.Foundation;

namespace Dydus.Windows;

/// <summary>
/// Enumerates present devices through SetupAPI/CfgMgr32 (never WMI: it is slow and misses data).
/// Read-only, no admin rights needed.
/// </summary>
public static class DeviceScanner
{
    /// <summary>Upper bound for one property value. Real values are a few hundred bytes.</summary>
    private const int MaxPropertyBytes = 64 * 1024;

    private delegate BOOL PropertyGetter(Span<byte> buffer, out DEVPROPTYPE type, out uint requiredSize);

    internal sealed record ClassInfo(string? Description, bool NoDisplayClass);

    public static IReadOnlyList<Device> Scan() =>
        Enumerate(SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_ALLCLASSES | SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_PRESENT);

    /// <summary>
    /// The present devices and the ones Windows knows that are not connected now (Device Manager's "Show hidden
    /// devices" lists them greyed out). They keep their driver, which Windows uses again when they come back.
    /// WHY two enumerations: <c>DIGCF_PRESENT</c> is the documented way to tell them apart. All devices are read
    /// first, so a device plugged in between the two reads counts as present.
    /// </summary>
    public static (IReadOnlyList<Device> Present, IReadOnlyList<Device> NotPresent) ScanWithNotPresent()
    {
        var all = Enumerate(SETUP_DI_GET_CLASS_DEVS_FLAGS.DIGCF_ALLCLASSES);
        var present = Scan();
        var presentIds = new HashSet<string>(present.Select(d => d.InstanceId), StringComparer.OrdinalIgnoreCase);
        return (present, [.. all.Where(d => !presentIds.Contains(d.InstanceId))]);
    }

    private static List<Device> Enumerate(SETUP_DI_GET_CLASS_DEVS_FLAGS flags)
    {
        // WHY: the interop structs are generated for the 64-bit layout (see the csproj). SP_DEVINFO_DATA is
        // packed differently in 32-bit SetupAPI, so a 32-bit process would read garbage.
        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("DYDUŚ must run as a 64-bit process.");
        }

        using var set = PInvoke.SetupDiGetClassDevs((Guid?)null, null, HWND.Null, flags);
        if (set.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetupDiGetClassDevs failed.");
        }

        var classes = new Dictionary<Guid, ClassInfo>();
        var infs = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var devices = new List<Device>();
        for (uint index = 0; ; index++)
        {
            var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
            if (!PInvoke.SetupDiEnumDeviceInfo(set, index, ref data))
            {
                var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
                if (error == WIN32_ERROR.ERROR_NO_MORE_ITEMS)
                {
                    break;
                }

                throw new Win32Exception((int)error, "SetupDiEnumDeviceInfo failed.");
            }

            devices.Add(ReadDevice(set, data, classes, infs));
        }

        return devices;
    }

    /// <summary>
    /// Reads one device again, e.g. after an action on it. Null when it is not present (not in the device tree).
    /// </summary>
    public static unsafe Device? Find(string instanceId)
    {
        ArgumentException.ThrowIfNullOrEmpty(instanceId);
        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("DYDUŚ must run as a 64-bit process.");
        }

        CONFIGRET located;
        fixed (char* id = instanceId)
        {
            // CM_LOCATE_DEVNODE_NORMAL finds the device only when it is in the device tree, like DIGCF_PRESENT.
            located = PInvoke.CM_Locate_DevNode(out _, id, CM_LOCATE_DEVNODE_FLAGS.CM_LOCATE_DEVNODE_NORMAL);
        }

        if (located != CONFIGRET.CR_SUCCESS)
        {
            return null;
        }

        using var set = PInvoke.SetupDiCreateDeviceInfoList((Guid?)null, HWND.Null);
        if (set.IsInvalid)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError(), "SetupDiCreateDeviceInfoList failed.");
        }

        var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
        if (!PInvoke.SetupDiOpenDeviceInfo(set, instanceId, HWND.Null, 0, ref data))
        {
            // ERROR_NO_SUCH_DEVINST: gone between the two calls.
            var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
            return error == WIN32_ERROR.ERROR_NO_SUCH_DEVINST
                ? null
                : throw new Win32Exception((int)error, "SetupDiOpenDeviceInfo failed.");
        }

        return ReadDevice(set, data, [], []);
    }

    private static Device ReadDevice(SafeHandle set, SP_DEVINFO_DATA data, Dictionary<Guid, ClassInfo> classes, Dictionary<string, string?> infs)
    {
        bool driverUnread = false;
        byte[]? AboutDriver(DEVPROPKEY key, DEVPROPTYPE type)
        {
            byte[]? raw = ReadDeviceProperty(set, data, key, type, out bool failed);
            driverUnread |= failed;
            return raw;
        }

        string? Text(DEVPROPKEY key) =>
            ReadDeviceProperty(set, data, key, DEVPROPTYPE.DEVPROP_TYPE_STRING) is { } raw ? PropertyDecoder.DecodeString(raw) : null;

        IReadOnlyList<string> List(DEVPROPKEY key) =>
            ReadDeviceProperty(set, data, key, DEVPROPTYPE.DEVPROP_TYPE_STRING_LIST) is { } raw ? PropertyDecoder.DecodeStringList(raw) : [];

        Guid? classGuid = data.ClassGuid == Guid.Empty ? null : data.ClassGuid;
        var classInfo = classGuid is { } guid ? GetClassInfo(guid, classes) : null;

        var (statusFlags, problemCode) = ReadStatus(data.DevInst);
        var hiddenByStatus = statusFlags is { } flags && (flags & (uint)CM_DEVNODE_STATUS_FLAGS.DN_NO_SHOW_IN_DM) != 0;

        return new Device
        {
            InstanceId = ReadInstanceId(set, data),
            FriendlyName = Text(PInvoke.DEVPKEY_Device_FriendlyName),
            Description = Text(PInvoke.DEVPKEY_Device_DeviceDesc),
            Manufacturer = Text(PInvoke.DEVPKEY_Device_Manufacturer),
            Enumerator = Text(PInvoke.DEVPKEY_Device_EnumeratorName),
            ParentInstanceId = Text(PInvoke.DEVPKEY_Device_Parent),
            Address = ReadDeviceProperty(set, data, PInvoke.DEVPKEY_Device_Address, DEVPROPTYPE.DEVPROP_TYPE_UINT32) is { } address
                ? PropertyDecoder.DecodeUInt32(address)
                : null,
            ClassGuid = classGuid,
            ClassName = Text(PInvoke.DEVPKEY_Device_Class),
            ClassDescription = classInfo?.Description,
            HardwareIds = List(PInvoke.DEVPKEY_Device_HardwareIds),
            CompatibleIds = List(PInvoke.DEVPKEY_Device_CompatibleIds),
            StatusFlags = statusFlags,
            ProblemCode = problemCode,
            IsHidden = hiddenByStatus || classInfo?.NoDisplayClass == true,
            LastConnected = ReadLastConnected(set, data),
            Driver = ReadDriver(AboutDriver, infs),

            // WHY: the only record of which extension INFs Windows applied (Windows 11; in the SDK's devpkey.h, no
            // Microsoft Learn page). pnputil /enum-devices /properties shows it as "Extension Driver Names".
            ExtensionConfigurations = AboutDriver(PInvoke.DEVPKEY_Device_ExtendedConfigurationIds, DEVPROPTYPE.DEVPROP_TYPE_STRING_LIST) is { } extensions
                ? PropertyDecoder.DecodeStringList(extensions)
                : [],

            // Last: the two above set it.
            DriverUnread = driverUnread,
        };
    }

    /// <summary>
    /// The later of arrival and removal. WHY both: a device unplugged while the PC was off has no removal date (most of the
    /// devices of the dev PC, 2026-12-24). Both properties are in the SDK's devpkey.h without a Microsoft Learn page;
    /// <c>pnputil /enum-devices /properties</c> and Device Manager's Details tab show them.
    /// </summary>
    private static DateTimeOffset? ReadLastConnected(SafeHandle set, SP_DEVINFO_DATA data)
    {
        DateTimeOffset? time(DEVPROPKEY key) =>
            ReadDeviceProperty(set, data, key, DEVPROPTYPE.DEVPROP_TYPE_FILETIME) is { } raw ? PropertyDecoder.DecodeFileTime(raw) : null;
        var arrived = time(PInvoke.DEVPKEY_Device_LastArrivalDate);
        var removed = time(PInvoke.DEVPKEY_Device_LastRemovalDate);
        return arrived is null || removed > arrived ? removed : arrived;
    }

    private static InstalledDriver? ReadDriver(Func<DEVPROPKEY, DEVPROPTYPE, byte[]?> read, Dictionary<string, string?> infs)
    {
        string? text(DEVPROPKEY key) => read(key, DEVPROPTYPE.DEVPROP_TYPE_STRING) is { } raw ? PropertyDecoder.DecodeString(raw) : null;
        string? inf = text(PInvoke.DEVPKEY_Device_DriverInfPath);
        var driver = new InstalledDriver
        {
            Version = text(PInvoke.DEVPKEY_Device_DriverVersion),
            Date = read(PInvoke.DEVPKEY_Device_DriverDate, DEVPROPTYPE.DEVPROP_TYPE_FILETIME) is { } date
                ? PropertyDecoder.DecodeFileTimeDate(date)
                : null,
            Provider = text(PInvoke.DEVPKEY_Device_DriverProvider),
            InfPath = inf,
            OriginalInf = inf is null ? null : OriginalInf(inf, infs),
            InfSection = text(PInvoke.DEVPKEY_Device_DriverInfSection),
            MatchingDeviceId = text(PInvoke.DEVPKEY_Device_MatchingDeviceId),
            Rank = read(PInvoke.DEVPKEY_Device_DriverRank, DEVPROPTYPE.DEVPROP_TYPE_UINT32) is { } rank
                ? PropertyDecoder.DecodeUInt32(rank)
                : null,
        };

        // No INF and no version means no driver is installed (e.g. Code 28 devices).
        return driver.InfPath is null && driver.Version is null ? null : driver;
    }

    /// <summary>
    /// The name an INF had before Windows renamed it to <c>oemNN.inf</c>: Windows keeps it in the driver store. Null for one that came
    /// with Windows (its name never changed) and when Windows can't tell.
    /// </summary>
    /// <param name="known">WHY: many devices share an INF, and each question takes half a millisecond (28 INFs, 14 ms on 2026-12-29).</param>
    private static string? OriginalInf(string inf, Dictionary<string, string?> known)
    {
        if (!inf.StartsWith("oem", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!known.TryGetValue(inf, out string? original))
        {
            try
            {
                original = Path.GetFileName(DriverBackup.DriverStoreInf(inf));
            }
            catch (Win32Exception)
            {
                // Only a detail: the scan goes on without it.
            }

            known[inf] = original;
        }

        return original;
    }

    private static string ReadInstanceId(SafeHandle set, SP_DEVINFO_DATA data)
    {
        // MAX_DEVICE_ID_LEN is 200 characters including the terminator, so this almost never grows.
        Span<char> buffer = stackalloc char[256];
        if (PInvoke.SetupDiGetDeviceInstanceId(set, data, buffer, out var required))
        {
            return TrimAtNul(buffer);
        }

        var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
        if (error == WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER && required <= MaxPropertyBytes / sizeof(char))
        {
            var heap = new char[required];
            if (PInvoke.SetupDiGetDeviceInstanceId(set, data, heap, out _))
            {
                return TrimAtNul(heap);
            }

            error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
        }

        throw new Win32Exception((int)error, "SetupDiGetDeviceInstanceId failed.");
    }

    private static (uint? Flags, uint? Problem) ReadStatus(uint devInst)
    {
        var result = PInvoke.CM_Get_DevNode_Status(out var status, out var problem, devInst, 0);
        if (result != CONFIGRET.CR_SUCCESS)
        {
            return (null, null);
        }

        // The problem number is only meaningful when DN_HAS_PROBLEM is set (CM_Get_DevNode_Status docs).
        var hasProblem = (status & CM_DEVNODE_STATUS_FLAGS.DN_HAS_PROBLEM) != 0;
        return ((uint)status, hasProblem ? (uint)problem : null);
    }

    internal static ClassInfo GetClassInfo(Guid classGuid, Dictionary<Guid, ClassInfo> cache)
    {
        if (cache.TryGetValue(classGuid, out var cached))
        {
            return cached;
        }

        var name = ReadClassProperty(classGuid, PInvoke.DEVPKEY_DeviceClass_Name, DEVPROPTYPE.DEVPROP_TYPE_STRING) is { } raw
            ? PropertyDecoder.DecodeString(raw)
            : null;
        var noDisplay = ReadClassProperty(classGuid, PInvoke.DEVPKEY_DeviceClass_NoDisplayClass, DEVPROPTYPE.DEVPROP_TYPE_BOOLEAN) is { } flag
            && PropertyDecoder.DecodeBoolean(flag) == true;

        var info = new ClassInfo(name, noDisplay);
        cache[classGuid] = info;
        return info;
    }

    private static byte[]? ReadDeviceProperty(SafeHandle set, SP_DEVINFO_DATA data, DEVPROPKEY key, DEVPROPTYPE expected) =>
        ReadDeviceProperty(set, data, key, expected, out _);

    private static byte[]? ReadDeviceProperty(SafeHandle set, SP_DEVINFO_DATA data, DEVPROPKEY key, DEVPROPTYPE expected, out bool failed) =>
        ReadProperty(
            (Span<byte> buffer, out DEVPROPTYPE type, out uint required) =>
                PInvoke.SetupDiGetDeviceProperty(set, data, key, out type, buffer, out required, 0),
            expected,
            out failed);

    private static byte[]? ReadClassProperty(Guid classGuid, DEVPROPKEY key, DEVPROPTYPE expected) =>
        ReadProperty(
            (Span<byte> buffer, out DEVPROPTYPE type, out uint required) =>
                PInvoke.SetupDiGetClassProperty(classGuid, key, out type, buffer, out required, PInvoke.DICLASSPROP_INSTALLER),
            expected,
            out _);

    /// <summary>
    /// Two-pass read: a stack buffer first, then exactly <c>RequiredSize</c> bytes on ERROR_INSUFFICIENT_BUFFER.
    /// Returns null when the property is missing (ERROR_NOT_FOUND), can't be read, has an unexpected type, or is over the size limit.
    /// </summary>
    /// <param name="failed">False when the null means that the device has no such property.</param>
    private static byte[]? ReadProperty(PropertyGetter get, DEVPROPTYPE expected, out bool failed)
    {
        failed = false;
        Span<byte> stack = stackalloc byte[512];
        if (get(stack, out var type, out var required))
        {
            failed = IsOther(type);
            return type == expected ? stack[..(int)Math.Min(required, (uint)stack.Length)].ToArray() : null;
        }

        var error = (WIN32_ERROR)Marshal.GetLastPInvokeError();
        if (error != WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER || required == 0 || required > MaxPropertyBytes)
        {
            failed = error != WIN32_ERROR.ERROR_NOT_FOUND;
            return null;
        }

        var heap = new byte[required];
        if (!get(heap, out type, out required) || type != expected)
        {
            failed = true;
            return null;
        }

        return required < heap.Length ? heap[..(int)required] : heap;

        // A property without a value has the type "empty" or "null": that is an answer.
        bool IsOther(DEVPROPTYPE got) => got != expected && got is not (DEVPROPTYPE.DEVPROP_TYPE_EMPTY or DEVPROPTYPE.DEVPROP_TYPE_NULL);
    }

    private static string TrimAtNul(ReadOnlySpan<char> buffer)
    {
        var nul = buffer.IndexOf('\0');
        return (nul >= 0 ? buffer[..nul] : buffer).ToString();
    }
}
