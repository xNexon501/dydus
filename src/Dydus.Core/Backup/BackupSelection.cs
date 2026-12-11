using Dydus.Core.DriverPackages;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;

namespace Dydus.Core.Backup;

/// <summary>A driver package to save, with the add-on packages that belong to its devices.</summary>
/// <param name="Devices">The devices whose driver this package is, connected ones first.</param>
/// <param name="Connected">At least one of them is connected.</param>
/// <param name="Addons">Extension INFs applied to the devices and drivers of their software components.</param>
public sealed record BackupItem(
    StorePackage Package,
    IReadOnlyList<Device> Devices,
    bool Connected,
    IReadOnlyList<StorePackage> Addons);

public enum BackupLeftOut
{
    /// <summary>A graphics card's package or one of its add-ons: a fresh one from the maker is installed instead.</summary>
    Graphics,

    /// <summary>A printer driver: Windows installs those through the print spooler, not by hardware ID.</summary>
    Printer,

    /// <summary>An extension INF or a component that belongs to a driver built into Windows.</summary>
    WindowsDriverAddon,

    /// <summary>
    /// Only software devices use it (e.g. PawnIO). WHY not saved: after a reinstall such a device does not exist until
    /// the program that makes it is installed again, and that program brings the driver.
    /// </summary>
    SoftwareDevice,
}

public sealed record BackupOmission(StorePackage Package, BackupLeftOut Reason);

/// <param name="Items">What can be saved, in name order.</param>
/// <param name="Omissions">Used packages that are not saved, and why.</param>
public sealed record BackupChoice(IReadOnlyList<BackupItem> Items, IReadOnlyList<BackupOmission> Omissions);

/// <summary>
/// Which third-party packages of the driver store go into a driver backup before a Windows reinstall: the ones a
/// device uses. Packages no device uses (old versions Windows kept) are not mentioned at all. Pure logic.
/// </summary>
public static class BackupSelection
{
    private static readonly Guid _printerClass = new("4d36e979-e325-11ce-bfc1-08002be10318");

    /// <summary>WHY a limit: the parent IDs come from a scan, and a loop in them must not hang the app.</summary>
    private const int MaxDepth = 32;

    /// <param name="platform">This PC's Windows, to read which devices an extension INF is for.</param>
    public static BackupChoice Find(
        IReadOnlyList<StorePackage> packages,
        IReadOnlyCollection<Device> present,
        IReadOnlyCollection<Device> notPresent,
        TargetPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(packages);
        ArgumentNullException.ThrowIfNull(present);
        ArgumentNullException.ThrowIfNull(notPresent);
        ArgumentNullException.ThrowIfNull(platform);

        var all = present.Concat(notPresent).ToList();
        var byId = new Dictionary<string, Device>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in all)
        {
            byId.TryAdd(device.InstanceId, device);
        }

        var connected = present.Select(d => d.InstanceId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var graphics = GpuDevices.Find(all).Select(g => g.Device)
            .Concat(GpuPackageComponents.Find(all))
            .Select(d => d.InstanceId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var published = packages
            .GroupBy(p => p.PublishedName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // WHY matched by their IDs when no device at all names one: Windows 10 does not record the applied extension INFs
        // (see Device.ExtensionConfigurations), and leaving them out would go unnoticed.
        var unrecorded = all.Any(d => d.ExtensionConfigurations.Count > 0)
            ? []
            : packages
                .Where(p => p.Inf.ClassGuid == StoreCleanup.ExtensionClass)
                .Select(p => (Package: p, Ids: p.Inf.GetModels(platform).SelectMany(m => m.DeviceIds).ToHashSet(StringComparer.OrdinalIgnoreCase)))
                .ToList();

        var drivers = new Dictionary<StorePackage, List<Device>>(ReferenceEqualityComparer.Instance);
        var addons = new Dictionary<StorePackage, HashSet<StorePackage>>(ReferenceEqualityComparer.Instance);
        var omitted = new Dictionary<StorePackage, BackupLeftOut>(ReferenceEqualityComparer.Instance);

        foreach (var device in all)
        {
            bool isGraphics = graphics.Contains(device.InstanceId);
            var own = PackageOf(device);
            if (own is not null)
            {
                if (IsPrinter(own))
                {
                    Omit(own, BackupLeftOut.Printer);
                }
                else if (isGraphics)
                {
                    Omit(own, BackupLeftOut.Graphics);
                }
                else if (IsComponent(device))
                {
                    AddTo(Owner(device), own);
                }
                else if (DeviceFixes.IsSoftwareDevice(device))
                {
                    // A package that serves a hardware device as well is still saved: see the omissions below.
                    Omit(own, BackupLeftOut.SoftwareDevice);
                }
                else if (drivers.TryGetValue(own, out var users))
                {
                    users.Add(device);
                }
                else
                {
                    drivers[own] = [device];
                }
            }

            foreach (var extension in ExtensionsOf(device))
            {
                AddTo(IsComponent(device) ? Owner(device) : device, extension);
            }
        }

        // WHY the driver's side wins: a package that also serves a device of its own (not only a graphics card) is
        // still needed for that device.
        var items = drivers
            .Select(d => new BackupItem(
                d.Key,
                [.. d.Value.OrderByDescending(x => connected.Contains(x.InstanceId)).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)],
                d.Value.Any(x => connected.Contains(x.InstanceId)),
                [.. (addons.GetValueOrDefault(d.Key) ?? []).Where(a => !drivers.ContainsKey(a)).OrderBy(a => a.OriginalName, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.PublishedName, StringComparer.OrdinalIgnoreCase)]))
            .OrderBy(i => i.Devices[0].DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Package.PublishedName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var saved = items.SelectMany(i => i.Addons.Prepend(i.Package)).ToHashSet<StorePackage>(ReferenceEqualityComparer.Instance);
        var omissions = omitted
            .Where(o => !saved.Contains(o.Key))
            .Select(o => new BackupOmission(o.Key, o.Value))
            .OrderBy(o => o.Reason)
            .ThenBy(o => o.Package.OriginalName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(o => o.Package.PublishedName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new BackupChoice(items, omissions);

        StorePackage? PackageOf(Device device) =>
            device.Driver?.InfPath is { } inf ? published.GetValueOrDefault(WindowsPath.FileName(inf)) : null;

        // Microsoft Learn, "Using an Extension INF File": of the matching extension INFs with one ExtensionId, Windows
        // applies only the one with the newest DriverVer, date first.
        IEnumerable<StorePackage> ExtensionsOf(Device device) => unrecorded.Count == 0
            ? device.ExtensionInfs.Select(name => published.GetValueOrDefault(name)).OfType<StorePackage>()
            : unrecorded
                .Where(e => device.HardwareIds.Concat(device.CompatibleIds).Any(e.Ids.Contains))
                .Select(e => e.Package)
                .GroupBy(p => p.Inf.ExtensionId?.ToString() ?? p.PublishedName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(p => p.Inf.DriverDate).ThenByDescending(p => p.Inf.DriverVersion).First());

        // The device a software component was made for: the first one up the tree that is no component itself.
        Device? Owner(Device component)
        {
            var current = component;
            for (int i = 0; i < MaxDepth; i++)
            {
                if (current.ParentInstanceId is not { } parent || !byId.TryGetValue(parent, out var up))
                {
                    return null;
                }

                if (!IsComponent(up))
                {
                    return up;
                }

                current = up;
            }

            return null;
        }

        void AddTo(Device? owner, StorePackage addon)
        {
            if (owner is not null && graphics.Contains(owner.InstanceId))
            {
                Omit(addon, BackupLeftOut.Graphics);
            }
            else if (owner is not null && DeviceFixes.IsSoftwareDevice(owner))
            {
                Omit(addon, BackupLeftOut.SoftwareDevice);
            }
            else if (owner is not null && PackageOf(owner) is { } driver && !ReferenceEquals(driver, addon) && !IsPrinter(driver))
            {
                if (!addons.TryGetValue(driver, out var set))
                {
                    addons[driver] = set = new HashSet<StorePackage>(ReferenceEqualityComparer.Instance);
                }

                set.Add(addon);
            }
            else
            {
                Omit(addon, BackupLeftOut.WindowsDriverAddon);
            }
        }

        void Omit(StorePackage package, BackupLeftOut reason) => omitted.TryAdd(package, reason);
    }

    /// <summary>
    /// A software component: Windows creates it for an <c>AddComponent</c> line of another device's INF, and its
    /// hardware ID starts with <c>SWC\</c> (Microsoft Learn, "Using a Component INF File"). After a reinstall it
    /// exists only once that other device has its driver, so its package is restored together with that driver.
    /// </summary>
    private static bool IsComponent(Device device) =>
        device.HardwareIds.Any(id => id.StartsWith(@"SWC\", StringComparison.OrdinalIgnoreCase));

    private static bool IsPrinter(StorePackage package) =>
        package.Inf.ClassGuid == _printerClass
        || string.Equals(package.Inf.Class?.Trim(), "Printer", StringComparison.OrdinalIgnoreCase);
}
