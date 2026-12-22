using Dydus.Core.DriverPackages;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Windows;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>
/// Takes a part of AMD's package out of Windows, or gives it back. WHY removed and not only left out of the install: a part
/// an earlier install put in stays with its own device and service.
/// </summary>
internal static class AmdParts
{
    /// <summary>
    /// The driver store folder of the installed part, or null when Windows does not have its package. With several versions
    /// the one its device uses, else the one added last.
    /// </summary>
    public static string? Find(AmdPart part)
    {
        var packages = DriverStore.Find(part.InfName);
        if (packages.Count == 0)
        {
            return null;
        }

        var device = DeviceScanner.Scan().FirstOrDefault(d => d.HardwareIds.Contains(part.HardwareId, StringComparer.OrdinalIgnoreCase));
        return packages.FirstOrDefault(p => device?.UsesInf(p.PublishedName) == true).Folder
            ?? packages.MaxBy(p => Directory.GetCreationTimeUtc(p.Folder)).Folder;
    }

    /// <summary>
    /// Uninstalls the part's devices, then removes its packages from the driver store. WHY the device first: Windows would
    /// uninstall it with the package anyway, but without saying whether it needs a restart. Seen in a VM (26.12.1): the
    /// part's services stop and go away with the package.
    /// </summary>
    /// <param name="backupFolder">The part's saved copy; its autostart entry is saved there too.</param>
    /// <returns>Whether Windows has to restart to finish it.</returns>
    /// <exception cref="IOException">Something is left of it; the message says what.</exception>
    public static bool Remove(AmdPart part, string backupFolder)
    {
        var saved = PartAutostart.Save(part, backupFolder);
        bool restart = RemovePackages(part);
        PartAutostart.RemoveLeftovers(part, saved);
        return restart;
    }

    private static bool RemovePackages(AmdPart part)
    {
        // Only published third-party packages whose own INF has the part's name. The hardware ID alone is not enough.
        var packages = DriverStore.ReadPackages(out _)
            .Where(p => string.Equals(p.OriginalName, part.InfName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        bool restart = false;
        var (present, notPresent) = DeviceScanner.ScanWithNotPresent();
        if (packages.Count == 0)
        {
            // WHY looked at: a package that could not be read is not in the list, and then the part is still there.
            return present.Any(d => d.HardwareIds.Contains(part.HardwareId, StringComparer.OrdinalIgnoreCase) && d.Driver is not null)
                ? throw new IOException($"{part.InfName} is installed, but its package could not be read")
                : false;
        }

        foreach (var device in present.Concat(notPresent).Where(d =>
            d.HardwareIds.Contains(part.HardwareId, StringComparer.OrdinalIgnoreCase) && packages.Any(p => d.UsesInf(p.PublishedName))))
        {
            var uninstalled = DeviceActions.Uninstall(device.InstanceId);
            if (!uninstalled.Succeeded)
            {
                throw new IOException($"{device.DisplayName} could not be uninstalled: {uninstalled.Error}");
            }

            restart |= uninstalled.RebootRequired;
        }

        // WHY looked at again: removing a package also uninstalls any device that still uses it, and nobody asked for another.
        // One that waits for the restart is still listed.
        var (now, _) = DeviceScanner.ScanWithNotPresent();
        foreach (var package in packages)
        {
            if (now.FirstOrDefault(d => d.UsesInf(package.PublishedName) && !d.HardwareIds.Contains(part.HardwareId, StringComparer.OrdinalIgnoreCase)) is { } user)
            {
                throw new IOException($"{package.PublishedName} stays, {user.DisplayName} uses it");
            }

            if (!DriverStore.Remove(package.PublishedName, out string? error))
            {
                throw new IOException($"{package.PublishedName} ({package.OriginalName}) could not be removed: {error ?? "Windows kept it"}");
            }
        }

        return restart;
    }

    /// <summary>
    /// Adds the saved part to the driver store. For most parts that is enough: the INF creates the part's device itself (seen in
    /// a VM). Noise suppression is a software component of the card, and the device it waits for went with the part.
    /// </summary>
    /// <returns>Whether Windows has to restart to finish it.</returns>
    /// <exception cref="PackageVerificationException">The saved copy failed its signature check.</exception>
    /// <exception cref="IOException">The copy is gone, or Windows refused it.</exception>
    public static bool Add(AmdPart part, string backupFolder)
    {
        var folder = DriverBackup.OpenEntry(backupFolder) ?? throw new IOException("the saved copy is gone");
        return File.Exists(Path.Combine(folder.FullName, part.InfName))
            ? AddFrom(part, folder.FullName)
            : throw new IOException($"the saved copy has no {part.InfName}");
    }

    internal static TargetPlatform Platform() => TargetPlatform.FromSystemInfo(SystemInfoReader.Read())
        ?? throw new PackageVerificationException("This system's architecture is not supported.");

    /// <summary><see cref="Add"/> from an admin-only folder that holds the part's files.</summary>
    internal static bool AddFrom(AmdPart part, string folder)
    {
        string path = Path.Combine(folder, part.InfName);

        // WHY checked like a new package, though only admins can write there: it goes into Windows with admin rights. WHY
        // without a connection too: as for a rollback.
        var inf = PackageInf.Read(part.InfName, DriverInf.Load(path), Platform());
        PackageVerifier.VerifyCoverage(folder, inf, ExpectedSigner.MicrosoftWhql, acceptRevocationOffline: true);
        var added = DriverInstaller.AddPackage(path);
        return added.Error is { } error ? throw new IOException(error) : added.RebootRequired || !ComesBack(part);
    }

    /// <summary>
    /// Whether the part's device is there with its driver, after the card was asked for it when it is not. WHY: seen on an RX
    /// 6800 XT, Windows took the package of noise suppression back and reported success, but the card's component was missing
    /// until Windows looked for it (or, without that, until the next start).
    /// </summary>
    private static bool ComesBack(AmdPart part)
    {
        var devices = DeviceScanner.Scan();
        if (IsThere(devices))
        {
            return true;
        }

        foreach (var card in devices.Where(d => d.ClassName == "Display" && d.HardwareIds.Any(id => id.StartsWith(@"PCI\VEN_1002&", StringComparison.OrdinalIgnoreCase))))
        {
            DeviceActions.FindChildren(card.InstanceId);
        }

        return IsThere(DeviceScanner.Scan());

        bool IsThere(IReadOnlyList<Device> now) => now.Any(d => d.Driver is not null && d.HardwareIds.Contains(part.HardwareId, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Gives the part's service the start type its INF in the driver store gives it, after another program disabled it
    /// (Radeon Software Slimmer does so). A driver service's devices are restarted, so that it loads now. True when a
    /// restart of Windows finishes it.
    /// </summary>
    /// <param name="folder">The part's driver store folder (<see cref="Find"/>).</param>
    public static bool RestoreService(AmdPart part, string folder)
    {
        string service = part.Service ?? throw new InvalidOperationException($"{part.InfName} has no service to give back.");
        int start = MakerValues.StartType(InfFile.Load(Path.Combine(folder, part.InfName)), service);
        bool restart = ServiceConfig.SetStart(service, start);
        if (start == AutoStart)
        {
            return restart;
        }

        foreach (var device in DeviceScanner.Scan().Where(d => d.HardwareIds.Contains(part.HardwareId, StringComparer.OrdinalIgnoreCase)))
        {
            var result = DeviceActions.Restart(device.InstanceId);
            restart |= !result.Succeeded || result.RebootRequired;
        }

        return restart;
    }

    private const int AutoStart = 2;
}
