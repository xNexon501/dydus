using System.Numerics;
using System.Runtime.InteropServices;
using Dydus.Core.Hardware;
using global::Windows.Win32;
using global::Windows.Win32.Foundation;
using global::Windows.Win32.System.SystemInformation;
using Microsoft.Win32;

namespace Dydus.Windows;

/// <summary>Processor, memory and firmware facts for the system information page. Read-only, no admin rights needed.</summary>
public static class MachineInfoReader
{
    public static MachineInfo Read()
    {
        var (cores, threads) = ReadProcessors();
        var firmware = ReadFirmware();
        return new MachineInfo
        {
            Cores = cores,
            LogicalProcessors = threads,
            InstalledMemoryBytes = ReadInstalledMemory(),
            UsableMemoryBytes = ReadUsableMemory(),
            Firmware = firmware,
            SecureBoot = firmware == FirmwareKind.Uefi ? ReadSecureBoot() : null,
            IsLaptop = PowerInfo.ReadIsLaptop(),
        };
    }

    /// <summary>
    /// Cores and threads in every processor group. WHY not <see cref="Environment.ProcessorCount"/>: it is limited by
    /// this process's affinity and job object, while the page describes the machine.
    /// </summary>
    private static unsafe (int? Cores, int? Threads) ReadProcessors()
    {
        uint length = 0;
        if (PInvoke.GetLogicalProcessorInformationEx(LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore, null, &length)
            || Marshal.GetLastPInvokeError() != (int)WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER
            || length == 0)
        {
            return (null, null);
        }

        // WHY a retry: processors can be hot-added between the size query and the read (the size then grows).
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = new byte[length];
            fixed (byte* start = buffer)
            {
                if (!PInvoke.GetLogicalProcessorInformationEx(
                    LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore, (SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX*)start, &length))
                {
                    if (Marshal.GetLastPInvokeError() == (int)WIN32_ERROR.ERROR_INSUFFICIENT_BUFFER)
                    {
                        continue;
                    }

                    return (null, null);
                }

                // WHY not sizeof(SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX) as the record size: the struct holds a union of
                // every relationship type, larger than a core record, and the records are variable-sized. Each record
                // starts with Relationship and Size (two 32-bit fields) and the next one follows after Size bytes.
                const uint headerSize = 8;
                int cores = 0, threads = 0;
                for (uint offset = 0; offset + headerSize <= length;)
                {
                    var info = (SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX*)(start + offset);
                    if (info->Size < headerSize || offset + info->Size > length)
                    {
                        break;
                    }

                    var coreEnd = (byte*)&info->Anonymous - (byte*)info + sizeof(PROCESSOR_RELATIONSHIP);
                    if (info->Relationship == LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore && info->Size >= coreEnd)
                    {
                        // A core's GroupCount is always 1: its logical processors are the set bits of one group mask.
                        cores++;
                        threads += BitOperations.PopCount((ulong)info->Anonymous.Processor.GroupMask[0].Mask);
                    }

                    offset += info->Size;
                }

                return cores > 0 ? (cores, threads > 0 ? threads : null) : (null, null);
            }
        }

        return (null, null);
    }

    /// <summary>
    /// RAM installed according to SMBIOS. Fails (null) when the SMBIOS data is malformed, e.g. a sum below what
    /// Windows can use.
    /// </summary>
    private static ulong? ReadInstalledMemory() =>
        PInvoke.GetPhysicallyInstalledSystemMemory(out var kilobytes) && kilobytes > 0 ? kilobytes * 1024 : null;

    private static unsafe ulong? ReadUsableMemory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)sizeof(MEMORYSTATUSEX) };
        return PInvoke.GlobalMemoryStatusEx(ref status) && status.ullTotalPhys > 0 ? status.ullTotalPhys : null;
    }

    private static FirmwareKind ReadFirmware()
    {
        FIRMWARE_TYPE type = default;
        return !OperatingSystem.IsWindowsVersionAtLeast(8) || !PInvoke.GetFirmwareType(ref type) ? FirmwareKind.Unknown : type switch
        {
            FIRMWARE_TYPE.FirmwareTypeUefi => FirmwareKind.Uefi,
            FIRMWARE_TYPE.FirmwareTypeBios => FirmwareKind.LegacyBios,
            _ => FirmwareKind.Unknown,
        };
    }

    /// <summary>
    /// Whether Secure Boot is on, as Windows recorded it at boot. WHY the registry and not the firmware variable: reading
    /// the "SecureBoot" UEFI variable needs the SeSystemEnvironmentPrivilege; Windows writes this value at boot and
    /// Microsoft's hardware certification (HLK) tests check it (1 = on). Null when the value is missing.
    /// </summary>
    private static bool? ReadSecureBoot()
    {
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var state = hklm.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
        return state?.GetValue("UEFISecureBootEnabled") is int value ? value == 1 : null;
    }
}
