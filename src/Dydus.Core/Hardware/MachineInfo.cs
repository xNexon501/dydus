namespace Dydus.Core.Hardware;

/// <summary>How the PC booted.</summary>
public enum FirmwareKind
{
    Unknown,
    LegacyBios,
    Uefi,
}

/// <summary>
/// Processor, memory and firmware facts for the system information page. Not part of hardware dumps. Every value is
/// null (or <see cref="FirmwareKind.Unknown"/>) when Windows could not tell.
/// </summary>
public sealed record MachineInfo
{
    /// <summary>Physical processor cores in all processor groups.</summary>
    public int? Cores { get; init; }

    /// <summary>Logical processors (threads) in all processor groups.</summary>
    public int? LogicalProcessors { get; init; }

    /// <summary>RAM installed according to the SMBIOS tables.</summary>
    public ulong? InstalledMemoryBytes { get; init; }

    /// <summary>RAM Windows can use (installed minus what firmware and hardware reserve).</summary>
    public ulong? UsableMemoryBytes { get; init; }

    public FirmwareKind Firmware { get; init; }

    /// <summary>Null on legacy BIOS PCs and when Windows has no Secure Boot state.</summary>
    public bool? SecureBoot { get; init; }

    /// <summary>Has a lid or a battery that isn't a UPS. Null when Windows could not say.</summary>
    public bool? IsLaptop { get; init; }
}
