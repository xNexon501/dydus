using System.Globalization;
using Dydus.Core.Gpu;
using Dydus.Engine;
using Dydus.Windows;

namespace Dydus.Cli;

/// <summary>
/// <c>dydus gpu</c>: the GPUs and what their vendors offer (read-only). <c>dydus gpu update</c>: installs
/// the vendor's package on one GPU (download, signature, restore point, backup of the display driver, silent install).
/// </summary>
internal static class GpuCommand
{
    // WHY MinValue: -1 / 10 is 0 in C#, so -1 would hide 0-9 %.
    private static int _lastPercent = int.MinValue;

    public static async Task<int> RunAsync(string[] options)
    {
        bool update = options is ["update", ..];
        string? deviceId = null;
        bool yes = false, skipRestorePoint = false, verbose = false;
        var channels = new GpuChannels();
        for (int i = update ? 1 : 0; i < options.Length; i++)
        {
            switch (options[i])
            {
                case "--channel" when i + 1 < options.Length:
                    if (WithChannel(channels, options[++i]) is not { } changed)
                    {
                        Console.Error.WriteLine($"Unknown channel: {options[i]}. Use game-ready, studio, recommended or optional.");
                        return 1;
                    }

                    channels = changed;
                    break;
                case "--device" when update && i + 1 < options.Length:
                    deviceId = options[++i];
                    break;
                case "--yes" when update:
                    yes = true;
                    break;
                case "--skip-restore-point" when update:
                    skipRestorePoint = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option: {options[i]}. Run 'dydus --help' for usage.");
                    return 1;
            }
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };

        try
        {
            return update
                ? await UpdateAsync(channels, deviceId, yes, skipRestorePoint, CheckCommand.Log(verbose), cancel.Token).ConfigureAwait(false)
                : await CheckAsync(channels, CheckCommand.Log(verbose), cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
    }

    private static GpuChannels? WithChannel(GpuChannels channels, string name) => name.ToLowerInvariant() switch
    {
        "game-ready" => channels with { Nvidia = GpuChannel.GameReady },
        "studio" => channels with { Nvidia = GpuChannel.Studio },
        "recommended" => channels with { Amd = GpuChannel.Recommended },
        "optional" => channels with { Amd = GpuChannel.Optional },
        _ => null,
    };

    private static async Task<int> CheckAsync(GpuChannels channels, Action<string>? log, CancellationToken ct)
    {
        // WHY only when elevated: the history folder is admin-only. Without it a release an earlier attempt showed is
        // no update for the card still shows as one; 'gpu update' (elevated) then says so.
        var history = Elevation.IsElevated() ? HistoryFile.TryOpen(out _)?.Current : null;
        var checks = await GpuChecker.CheckAsync(DeviceScanner.Scan(), channels, history, log, ct).ConfigureAwait(false);
        if (checks.Count == 0)
        {
            Console.WriteLine("No NVIDIA, AMD or Intel graphics card found.");
            return 0;
        }

        foreach (var check in checks)
        {
            Print(check);
        }

        int updates = checks.Count(c => c.HasUpdate);
        Console.WriteLine(updates == 0
            ? "No graphics driver updates."
            : $"{updates} graphics driver update(s). Install with 'dydus gpu update' (administrator terminal).");
        return checks.Any(c => c.Error is not null) ? 1 : 0;
    }

    private static async Task<int> UpdateAsync(GpuChannels channels, string? deviceId, bool yes, bool skipRestorePoint, Action<string>? log, CancellationToken ct)
    {
        if (!Elevation.IsElevated())
        {
            Console.Error.WriteLine("Error: 'dydus gpu update' installs drivers and needs an administrator terminal (Run as administrator).");
            return 4;
        }

        // WHY first: COM security can only be set before anything in the process uses COM. System Restore needs it.
        if (!RestorePoint.InitializeComSecurity())
        {
            Console.Error.WriteLine("Warning: COM security was already set; creating a restore point may fail.");
        }

        using var runLock = RunLock.TryTake();
        if (runLock is null)
        {
            Console.Error.WriteLine(UpdateCommand.LockHeldMessage);
            return 2;
        }

        if (HistoryCommands.OpenHistory() is not { } history)
        {
            return 2;
        }

        var checks = await GpuChecker.CheckAsync(DeviceScanner.Scan(), channels, history.Current, log, ct).ConfigureAwait(false);
        var withUpdate = checks
            .Where(c => c.HasUpdate && (deviceId is null || string.Equals(c.Gpu.Device.InstanceId, deviceId, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        foreach (var check in checks.Where(c => c.Error is not null))
        {
            Console.Error.WriteLine($"Note: {check.Gpu.Device.DisplayName}: {check.Error}");
        }

        foreach (var check in checks.Where(c => c.EarlierAttempt is not null && (deviceId is null || string.Equals(c.Gpu.Device.InstanceId, deviceId, StringComparison.OrdinalIgnoreCase))))
        {
            Console.Error.WriteLine($"Note: {check.Gpu.Device.DisplayName}: {NotAnUpdateText(check)}");
        }

        if (withUpdate.Count == 0)
        {
            Console.WriteLine(deviceId is null ? "No graphics driver updates." : $"No graphics driver update for device '{deviceId}'.");
            return deviceId is null ? 0 : 1;
        }

        // WHY one GPU per run: each vendor installer runs on its own, takes long and may need a restart; two in one
        // run would need a second restore point decision and mix two vendors' failures.
        if (withUpdate.Count > 1)
        {
            Console.Error.WriteLine("More than one graphics card has an update. Pick one with --device <instance-id>:");
            foreach (var c in withUpdate)
            {
                Console.Error.WriteLine($"  {c.Gpu.Device.DisplayName}: {c.Gpu.Device.InstanceId}");
            }

            return 1;
        }

        var chosen = withUpdate[0];
        var offer = chosen.Offer!;
        Console.WriteLine($"Will install {offer.Title} ({offer.Date:yyyy-MM-dd}) on {chosen.Gpu.Device.DisplayName}.");
        Console.WriteLine($"     current driver {chosen.Gpu.Device.Driver?.Version ?? "none"}, download {Size(offer.SizeBytes)} from {offer.DownloadFrom}");
        if (offer.Vendor == GpuVendor.Intel)
        {
            Console.WriteLine("Installs Intel's WHQL display driver from the Microsoft Update Catalog, with the helper components");
            Console.WriteLine("the driver package itself brings. No Intel installer runs. The screen may go dark for a moment.");
            Console.WriteLine("A rollback later puts back the previous display driver, not those helper components.");
        }
        else
        {
            Console.WriteLine("Installs the display driver and the card's HDMI audio driver, with the helper components the driver");
            Console.WriteLine($"package itself brings, but no {offer.Vendor} apps. The screen may go dark for a moment during the install.");
            Console.WriteLine("A rollback later puts back the previous drivers, not those helper components.");
        }
        Console.WriteLine();
        if (!yes && !UpdateCommand.Confirm("Install the graphics driver?"))
        {
            Console.WriteLine("Nothing installed.");
            return 0;
        }

        var outcome = await GpuUpdater.RunAsync(chosen, history, new UpdateOptions(skipRestorePoint), new SyncProgress<UpdateEvent>(PrintProgress), ct).ConfigureAwait(false);
        switch (outcome.Stop)
        {
            case UpdateStop.NoRestorePoint:
                Console.Error.WriteLine(outcome.RestorePointResult is RestorePointResult.Disabled or RestorePointResult.DisabledByPolicy
                    ? $"Error: {outcome.RestorePointError}, so no restore point can be created. Nothing was installed. Turn System Restore on, or run again with --skip-restore-point."
                    : $"Error: could not create a restore point ({outcome.RestorePointError}). Nothing was installed. Run again with --skip-restore-point to install without one.");
                return UpdateCommand.Finish(outcome.Entries, json: false, 3);
            case UpdateStop.Cancelled:
                UpdateCommand.Finish(outcome.Entries, json: false, 130);
                Console.Error.WriteLine("Cancelled. Nothing was installed.");
                return 130;
            default:
                return UpdateCommand.Finish(outcome.Entries, json: false, outcome.AllSucceeded ? 0 : 3);
        }
    }

    private static void Print(GpuCheck check)
    {
        var device = check.Gpu.Device;
        Console.WriteLine(device.DisplayName);
        Console.WriteLine($"     driver {device.Driver?.Version ?? "none"}{(device.Driver?.Date is { } date ? $" ({date:yyyy-MM-dd})" : "")}, {device.Driver?.Provider ?? "no provider"}");
        if (check.Error is not null)
        {
            Console.WriteLine($"     {check.Error}");
        }
        else if (check.Offer is not { } offer)
        {
            Console.WriteLine(check.Gpu.Vendor == GpuVendor.Intel
                ? "     The Microsoft Update Catalog has no Intel WHQL driver for this card."
                : $"     {check.Gpu.Vendor} offers no {check.Channel} driver for this card.");
        }
        else
        {
            string state = check.State switch
            {
                GpuUpdateState.UpdateAvailable => "UPDATE AVAILABLE",

                // WHY its own text: the catalog is often behind Intel's site, so "up to date" would claim too much.
                GpuUpdateState.UpToDate when check.Gpu.Vendor == GpuVendor.Intel => "nothing newer in the Microsoft Update Catalog",
                GpuUpdateState.UpToDate => "up to date",
                GpuUpdateState.NotInstalled => $"INSTALL AVAILABLE: the card has no {check.Gpu.Vendor} driver now (none, or Windows' basic display driver)",
                GpuUpdateState.NoVendorDriver => $"not offered: the card runs a driver from {device.Driver?.Provider ?? "another provider"}, not from {check.Gpu.Vendor} (often a laptop maker's driver)",
                GpuUpdateState.NotAnUpdateForThisCard => NotAnUpdateText(check),
                GpuUpdateState.CardSpecificDriver => "not offered: the current driver is made for this exact card (often by the laptop maker), and this one is generic",
                _ => "not offered: the installed version can't be compared",
            };
            Console.WriteLine($"     {(check.Channel == GpuChannel.Whql ? "WHQL" : check.Channel)}: {offer.Title} ({offer.Date:yyyy-MM-dd}), {state}");
        }

        if (GpuChecker.PointsToIntel(check))
        {
            Console.WriteLine("     Intel's own site may have a newer driver (DYDUŚ doesn't download from it):");
            Console.WriteLine($"     {GpuChecker.IntelDriverPage}");
        }

        Console.WriteLine();
    }

    private static string NotAnUpdateText(GpuCheck check) =>
        $"not offered: an attempt on {check.EarlierAttempt!.Time.ToLocalTime():yyyy-MM-dd} showed {check.Offer!.Version} is not an update for this card's current driver (often a laptop maker's driver; check the maker's support page)";

    private static string Size(long? bytes) =>
        bytes is { } b ? string.Create(CultureInfo.InvariantCulture, $"{b / 1048576.0:0} MB") : "unknown size";

    private static void PrintProgress(UpdateEvent e)
    {
        switch (e)
        {
            case DownloadStarted:
                Console.Error.WriteLine("Downloading the driver package...");
                break;
            case DownloadProgressed { Progress.TotalBytes: > 0 } p:
                int percent = (int)(p.Progress.Bytes * 100 / p.Progress.TotalBytes!.Value);
                if (percent / 10 != _lastPercent / 10)
                {
                    _lastPercent = percent;
                    Console.Error.WriteLine($"  {percent}%");
                }

                break;
            case CatalogQuotaWait q:
                Console.Error.WriteLine(UpdateCommand.CatalogWaitText(q.Wait));
                break;
            case VerifyStarted:
                Console.Error.WriteLine("Checking the signature...");
                break;
            case GpuPackageExtracting:
                Console.Error.WriteLine("Unpacking and checking the drivers...");
                break;
            case GpuPartSkipped p:
                Console.Error.WriteLine($"{p.Device.DisplayName} is left as it is: {p.Reason}");
                break;
            case RestorePointStarted:
                Console.Error.WriteLine("Creating a restore point...");
                break;
            case RestorePointReused r:
                string when = r.Point.CreationTime is { } time ? $" from {time.ToLocalTime():yyyy-MM-dd HH:mm}" : "";
                Console.Error.WriteLine($"Windows creates at most one restore point per 24 hours, so it kept the existing one{when} (#{r.Point.SequenceNumber}). It also covers this run.");
                break;
            case RestorePointNotClosed:
                Console.Error.WriteLine("Warning: could not close the restore point.");
                break;
            case GpuInstallStarted s:
                Console.Error.WriteLine($"Installing {s.Version} on {s.Device.DisplayName}. This can take several minutes; Ctrl+C no longer stops it...");
                break;
            case WorkFolderNotDeleted w:
                Console.Error.WriteLine($"Warning: could not delete {w.Path}: {w.Error}");
                break;
        }
    }
}
