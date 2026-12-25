using System.ComponentModel;
using System.Text;
using Dydus.Cli;
using Dydus.Core;
using Dydus.Engine;
using Dydus.Windows;

// Device names often contain non-ASCII characters (trademark signs, localized names), and JSON must be UTF-8.
Console.OutputEncoding = Encoding.UTF8;

// Often run from an administrator terminal: files in the user's profile are read and written as the logged-on user.
UserProfile.UseRunner(ShellUser.Run);

// Tells the installer to wait until this command ends (it may be installing a driver).
RunningMarker.Hold();

try
{
    return args switch
    {
        ["--version"] => PrintVersion(),
        ["--licenses"] => PrintLicenses(),
        [] or ["--help"] or ["-h"] => PrintUsage(Console.Out, 0),
        ["scan", .. var rest] => Commands.Scan(rest),
        ["export-dump", .. var rest] => Commands.ExportDump(rest),
        ["check", .. var rest] => await CheckCommand.RunAsync(rest),
        ["report", .. var rest] => await CheckCommand.ReportAsync(rest),
        ["update", .. var rest] => await UpdateCommand.RunAsync(rest),
        ["acer", .. var rest] => await UpdateCommand.RunAsync(rest, acerPack: true),
        ["gpu", .. var rest] => await GpuCommand.RunAsync(rest),
        ["history", .. var rest] => HistoryCommands.History(rest),
        ["rollback", .. var rest] => HistoryCommands.Rollback(rest),
        ["fix", .. var rest] => FixCommand.Run(rest),
        ["cleanup", .. var rest] => await CleanupCommand.RunAsync(rest),
        ["background", .. var rest] => BackgroundCommand.Run(rest),
        ["offline", .. var rest] => await OfflineCommand.RunAsync(rest),
        ["backup", .. var rest] => await BackupCommand.RunAsync(rest),
        _ => PrintUsage(Console.Error, 1),
    };
}
catch (Exception ex) when (ex is Win32Exception or PlatformNotSupportedException or UnauthorizedAccessException or IOException)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 2;
}

static int PrintVersion()
{
    Console.WriteLine($"{ProductInfo.Name} {ProductInfo.Version}");
    return 0;
}

static int PrintLicenses()
{
    Console.WriteLine(ProductInfo.ReadNotices());
    return 0;
}

static int PrintUsage(TextWriter writer, int exitCode)
{
    writer.WriteLine($"{ProductInfo.Name} ({ProductInfo.LongName}) {ProductInfo.Version} - {ProductInfo.Tagline}");
    writer.WriteLine();
    writer.WriteLine("Usage:");
    writer.WriteLine("  dydus scan [--all] [--json]");
    writer.WriteLine("      List devices like Device Manager does. --all also lists hidden devices.");
    writer.WriteLine("      --json prints every present device as JSON (not anonymized).");
    writer.WriteLine("  dydus export-dump [<file>] [--no-anonymize]");
    writer.WriteLine("      Save a hardware dump to a JSON file. Serial numbers, MAC addresses and");
    writer.WriteLine("      personal device names are removed unless --no-anonymize is given.");
    writer.WriteLine("  dydus check [--json] [--from-dump <file>] [--verbose]");
    writer.WriteLine("      Look for newer drivers via Windows Update and the Microsoft Update Catalog.");
    writer.WriteLine("      Read-only: nothing is downloaded or installed. --from-dump checks a saved dump's");
    writer.WriteLine("      devices against the catalog only (Windows Update can only check this PC).");
    writer.WriteLine("      --verbose logs every catalog request to stderr.");
    writer.WriteLine("  dydus report [<file>] [--verbose]");
    writer.WriteLine("      Run the check and save a driver report: every device, its installed driver and the update");
    writer.WriteLine("      found for it. A .csv file gets CSV for Excel, any other name plain text. Read-only.");
    writer.WriteLine("  dydus update [--missing | --device <instance-id>...] [--yes] [--skip-restore-point] [--json] [--verbose]");
    writer.WriteLine("      Check, show the plan, ask, then download, verify and install the updates. Needs an");
    writer.WriteLine("      administrator terminal. Creates one restore point and backs up every replaced driver.");
    writer.WriteLine("      Storage controllers are only updated when named with --device.");
    writer.WriteLine("      --missing installs only drivers for devices that have none, or whose driver does not work.");
    writer.WriteLine("  dydus acer [--device <instance-id>]... [--yes] [--skip-restore-point] [--json] [--verbose]");
    writer.WriteLine("      Like update, with Acer's driver pack for this model (TravelMate): downloads the whole");
    writer.WriteLine("      pack (about 2 GB), offers the drivers in it that are newer, and installs the chosen ones.");
    writer.WriteLine("      Nothing in the pack is run; only drivers signed by Microsoft (WHQL) are installed.");
    writer.WriteLine("  dydus gpu [--channel <name>]... [--verbose]");
    writer.WriteLine("      List the NVIDIA, AMD and Intel graphics cards and the vendor's newest driver for each.");
    writer.WriteLine("      Channels: game-ready (default) or studio for NVIDIA, recommended (default) or optional");
    writer.WriteLine("      for AMD. Intel: WHQL drivers from its own list and Microsoft's catalog. Read-only.");
    writer.WriteLine("  dydus gpu update [--device <instance-id>] [--channel <name>]... [--yes] [--skip-restore-point]");
    writer.WriteLine("      Install the vendor's driver package on one graphics card, silently (administrator");
    writer.WriteLine("      terminal). Creates a restore point and backs up the current display driver.");
    writer.WriteLine("      The advanced options ticked in the app are applied too.");
    writer.WriteLine("  dydus history [--json]");
    writer.WriteLine("      List past installs with their IDs (administrator terminal).");
    writer.WriteLine("  dydus rollback <id> [--yes]");
    writer.WriteLine("      Put back the driver an update replaced, on that one device, or undo an advanced");
    writer.WriteLine("      option of a graphics card (administrator terminal).");
    writer.WriteLine("  dydus fix");
    writer.WriteLine("      List the devices that report a problem (a Device Manager error code) and the fixes for each.");
    writer.WriteLine("  dydus fix <instance-id> restart|reinstall|enable [--yes]");
    writer.WriteLine("      Restart the device, uninstall it and let Windows find it again with the best driver it");
    writer.WriteLine("      already has, or enable a disabled device (administrator terminal). Nothing is downloaded.");
    writer.WriteLine("  dydus cleanup [--not-connected] [--extensions] [--this-pc]");
    writer.WriteLine("      List old third-party driver packages in the driver store: older versions no device uses.");
    writer.WriteLine("      --not-connected also lists packages used only by devices that are not connected.");
    writer.WriteLine("      --extensions also lists older extension packages no device names as applied (that Windows");
    writer.WriteLine("      record is undocumented, so they are left out by default).");
    writer.WriteLine("      --this-pc also lists older packages whose newer version supports less hardware, but everything");
    writer.WriteLine("      this PC has had so far (left out by default: other hardware may come one day).");
    writer.WriteLine("  dydus cleanup --remove [--not-connected] [--extensions] [--this-pc] [--yes] [--skip-restore-point]");
    writer.WriteLine("      Remove the listed packages after a restore point (administrator terminal). Devices that");
    writer.WriteLine("      are not connected are uninstalled first. Right before each removal it checks again that");
    writer.WriteLine("      no device uses the package.");
    writer.WriteLine("  dydus offline save <folder>");
    writer.WriteLine("      On a PC without internet: save its device list (anonymized) to <folder>\\DYDUS-offline,");
    writer.WriteLine("      e.g. on a USB stick. An earlier list and its downloaded drivers there are replaced.");
    writer.WriteLine("  dydus offline download <folder> [--network-only] [--yes] [--verbose]");
    writer.WriteLine("      On a PC with internet: check that list (PC maker's catalog, Microsoft Update Catalog, and NVIDIA");
    writer.WriteLine("      or AMD for a graphics card; Windows Update can only check this PC), then download, verify and");
    writer.WriteLine("      save the updates to the folder. A graphics driver has up to 1 GB. Installs nothing here.");
    writer.WriteLine("      --network-only: only network adapters (administrator terminal).");
    writer.WriteLine("  dydus offline install <folder> [--yes] [--skip-restore-point] [--json] [--verbose]");
    writer.WriteLine("      Back on the PC without internet: like update, from the folder. Every package is checked");
    writer.WriteLine("      again (SHA-256, signature, fits the device) before it is installed (administrator terminal).");
    writer.WriteLine("  dydus backup save <folder> [--not-connected]");
    writer.WriteLine("      Before a Windows reinstall: copy the drivers this PC uses into a new folder in <folder>, e.g.");
    writer.WriteLine("      on a USB stick (administrator terminal). Without graphics card and printer drivers.");
    writer.WriteLine("      --not-connected: also the drivers of devices that are not connected now.");
    writer.WriteLine("  dydus backup restore <folder> [--device <instance-id>]... [--yes] [--skip-restore-point] [--json] [--verbose]");
    writer.WriteLine("      After the reinstall: like update, from the newest backup in <folder>. Every driver is checked");
    writer.WriteLine("      again (SHA-256, signature, fits the device) before it is installed (administrator terminal).");
    writer.WriteLine("      Storage controllers are only restored when named with --device.");
    writer.WriteLine("  dydus background [status]");
    writer.WriteLine("      Show whether the background check is on, how often it runs, and its last and next check.");
    writer.WriteLine("  dydus background on [--frequency daily|weekly|monthly]");
    writer.WriteLine("      Turn the background check on (weekly by default; administrator terminal). A Task Scheduler");
    writer.WriteLine("      task runs dydus-notifier.exe as you: it checks for updates and shows a notification.");
    writer.WriteLine("      It never installs anything.");
    writer.WriteLine("  dydus background off [--uninstall]");
    writer.WriteLine("      Turn it off: removes the task, its notification registration and its files.");
    writer.WriteLine("      --uninstall (used by the uninstaller) also removes a task another account turned on.");
    writer.WriteLine("  dydus --version");
    writer.WriteLine("  dydus --licenses");
    writer.WriteLine("      The libraries DYDUŚ uses and their licenses.");
    writer.WriteLine();
    writer.WriteLine("Exit codes:");
    writer.WriteLine("  0     done, or nothing to do");
    writer.WriteLine("  1     wrong option, or the named device has nothing to install");
    writer.WriteLine("  2     could not start, e.g. a file can't be read or another DYDUŚ is changing drivers");
    writer.WriteLine("  3     something failed or could not be checked; the output says what");
    writer.WriteLine("  4     needs an administrator terminal");
    writer.WriteLine("  130   cancelled");
    writer.WriteLine("  3010  done, restart Windows to finish");
    return exitCode;
}
