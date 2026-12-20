using System.Globalization;
using Dydus.Core.Drivers;

namespace Dydus.Core.Gpu;

public enum GpuInstallStatus
{
    Installed,

    /// <summary>Installed; Windows must restart before everything is active.</summary>
    RebootRequired,

    Failed,
}

/// <summary>What the vendor's installer said about its own run.</summary>
/// <param name="Message">Why it failed, or a warning; null when all went well.</param>
public sealed record GpuInstallerReport(GpuInstallStatus Status, string? Message);

/// <summary>
/// How a GPU vendor's installer is run silently and how its result is read. Only NVIDIA's installer is run: from
/// AMD's package DYDUŚ installs the driver INFs itself (see <see cref="AmdDriverPackage"/>).
/// </summary>
public static class GpuInstaller
{
    /// <summary>
    /// Command line arguments, one per element (for <c>ProcessStartInfo.ArgumentList</c>, never joined into a string).
    /// NVIDIA: <c>-s</c> silent, <c>-n</c> no restart, then the components to install (NVIDIA Driver Installation
    /// Guide: <c>setup.exe -s -n Display.Driver</c> "installs only the display driver"). WHY name them: without names
    /// the package also installs the NVIDIA App and its telemetry; the display driver and the card's HDMI audio driver
    /// are all a driver update needs. The outer self-extractor hands the arguments to its <c>setup.exe</c> unchanged
    /// (seen in a VM with the 621.40 package). Clean install switches are never passed: they remove settings the user
    /// didn't ask to lose.
    /// PhysX only next to these two: on its own it took the HDMI audio driver away (seen in a VM with 621.47).
    /// </summary>
    /// <param name="pcf">Also name <see cref="NvidiaPcf.Component"/>, as <see cref="NvidiaPcf.Decide"/> said.</param>
    public static IReadOnlyList<string> Arguments(GpuVendor vendor, IReadOnlyCollection<GpuOption>? chosen = null, bool pcf = false) => vendor switch
    {
        GpuVendor.Nvidia =>
        [
            "-s", "-n", "Display.Driver", "HDAudio.Driver",
            .. chosen?.Contains(GpuOption.PhysX) == true ? ["Display.PhysX"] : Array.Empty<string>(),
            .. pcf ? [NvidiaPcf.Component] : Array.Empty<string>(),
        ],
        _ => throw new ArgumentException($"No silent install for {vendor}.", nameof(vendor)),
    };

    /// <summary>
    /// Whether the installer file is the version that was offered. AMD writes the release into the EXE's file version
    /// (26.11.2 -> 26.11.2.0, seen on the real package). NVIDIA: not checked (null), its file version is the
    /// self-extractor's own (1.0.16 on 621.40). WHY check at all: the signed file must be the release the user was
    /// shown, not an older one the vendor also signed.
    /// </summary>
    public static bool? InstallerVersionMatches(GpuVendor vendor, string? fileVersion, string offeredVersion)
    {
        ArgumentNullException.ThrowIfNull(offeredVersion);
        if (vendor != GpuVendor.Amd)
        {
            return null;
        }

        return Version.TryParse(fileVersion?.Trim(), out var file)
            && Version.TryParse(offeredVersion.Trim(), out var offered)
            && Normalize(file) == Normalize(offered);

        static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));
    }

    /// <summary>
    /// What the installer's exit code says. NVIDIA's self-extractor waits for its setup and passes its exit code
    /// through (seen in a VM, 2026-11-30): 0 = installed, 1 = installed, restart needed (NVIDIA's enterprise
    /// documentation); anything else failed. Whether the driver really changed is decided afterwards by
    /// <see cref="Decide"/>.
    /// </summary>
    public static GpuInstallerReport Interpret(GpuVendor vendor, int exitCode) => vendor switch
    {
        GpuVendor.Nvidia => exitCode switch
        {
            0 => new(GpuInstallStatus.Installed, null),
            1 => new(GpuInstallStatus.RebootRequired, null),
            _ => new(GpuInstallStatus.Failed, $"the NVIDIA installer ended with code {Code(exitCode)}"),
        },
        _ => throw new ArgumentException($"No silent install for {vendor}.", nameof(vendor)),
    };

    /// <summary>
    /// The history result for the GPU, from the installer's report and the device afterwards. WHY the device decides:
    /// the vendor package holds several parts (display, audio), and one of them failing must not hide that the
    /// display driver did change; a "success" while the device still runs the old driver and no restart is pending
    /// is not one.
    /// </summary>
    /// <param name="before">The device's driver version before the install.</param>
    /// <param name="after">The device's driver version after the install; null when it has none or can't be read.</param>
    /// <param name="restartPending">Windows marks the device as needing a restart (<c>DN_NEED_RESTART</c> or problem 14).</param>
    public static GpuInstallerReport Decide(GpuInstallerReport report, DriverVersion? before, DriverVersion? after, bool restartPending)
    {
        ArgumentNullException.ThrowIfNull(report);
        bool changed = after is not null && (before is null || after > before);
        bool restart = restartPending || report.Status == GpuInstallStatus.RebootRequired;
        if (changed)
        {
            string? message = report.Status == GpuInstallStatus.Failed
                ? $"the driver is installed, but {report.Message}"
                : report.Message;
            return new(restart ? GpuInstallStatus.RebootRequired : GpuInstallStatus.Installed, message);
        }

        if (report.Status == GpuInstallStatus.Failed)
        {
            return report;
        }

        if (restart)
        {
            return new(GpuInstallStatus.RebootRequired, report.Message);
        }

        string still = $"the installer reported success, but the device still runs {after?.ToString() ?? "no driver"}";
        return new(GpuInstallStatus.Failed, report.Message is null ? still : $"{still} ({report.Message})");
    }

    /// <summary>NVIDIA's large codes read better in hex (0xE6000100 with no NVIDIA GPU, seen in a VM).</summary>
    private static string Code(int exitCode) =>
        exitCode is >= 0 and < 0x10000
            ? exitCode.ToString(CultureInfo.InvariantCulture)
            : "0x" + exitCode.ToString("X8", CultureInfo.InvariantCulture);
}
