using Dydus.Core.Inf;
using Dydus.Core.Logging;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// Drivers from an offline folder (step 3 on the Tools tab): this PC's devices are compared with the folder's
/// packages, and the results screen, confirmation, restore point and install are the usual ones.
/// </summary>
public sealed partial class DriversPage
{
    /// <summary>The offline folder the shown results come from; null for a normal check.</summary>
    private OfflineCheck? _offline;

    /// <summary>Whether a folder can be opened now: no check or update runs on this tab.</summary>
    internal bool CanOpenOfflineFolder => !_updating && !IsChecking;

    /// <summary>
    /// Scans this PC and shows the drivers of <paramref name="folder"/> (an offline folder) for its devices. Nothing is
    /// downloaded; the network is not used.
    /// </summary>
    internal async void OpenOfflineFolder(string folder)
    {
        if (!CanOpenOfflineFolder || !await TakeOverAsync())
        {
            return;
        }

        DiscardAcerPack();
        _offline = null;
        ErrorBar.IsOpen = false;
        ReportBar.IsOpen = false;
        var view = ShowSteps("Check_OfflineTitle", CheckSteps.Step("Step_Scan"), CheckSteps.Step("Step_OfflineRead"));
        var (scan, read) = (view.Items[0], view.Items[1]);
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        try
        {
            view.Run(scan);
            view.Log($"Scanning the hardware, then reading the offline folder {folder}");
            var dump = await Task.Run(UpdateChecker.TakeDump, cancel.Token);
            CheckSteps.Done(scan, Strings.Format("Step_ScanDone", dump.Devices.Count));
            view.Log($"{dump.Devices.Count} devices found");
            if (TargetPlatform.FromSystemInfo(dump.System) is not { } platform)
            {
                ShowError(Strings.Format("Error_Architecture", dump.System.Architecture));
                view.Save(LogResult.Failed, $"unsupported processor architecture {dump.System.Architecture}");
                return;
            }

            view.Run(read);
            var offline = await Task.Run(() => OfflineDrivers.Check(folder, dump.Devices, platform), cancel.Token);
            CheckSteps.Done(read, Strings.Format("Step_OfflineReadDone", offline.Manifest.Packages.Count));
            view.Log($"{offline.Manifest.Packages.Count} packages in the folder, downloaded {offline.Manifest.CreatedUtc:yyyy-MM-dd HH:mm} UTC with DYDUŚ {offline.Manifest.ToolVersion}");
            view.Finish();
            LogOutcome(view, offline.Run);
            _offline = offline;
            ShowResults(dump, platform, offline.Run, view);
        }
        catch (OperationCanceledException)
        {
            view.Log("Reading the folder cancelled");
            view.Save(LogResult.Cancelled, "cancelled");
            Show(StartPanel);
        }
        catch (Exception ex)
        {
            // WHY every exception: an async void method; a damaged folder or a stick pulled out must not end the app.
            view.Log($"Reading the folder failed: {ex.Message}");
            view.Save(LogResult.Failed, ex.Message);
            ShowError(Strings.Format("Error_OfflineFolder", ex.Message));
        }
        finally
        {
            _cancel = null;
        }
    }

    private void ShowOfflineBar(bool fromFolder)
    {
        if (fromFolder && _offline is { } offline)
        {
            string date = offline.Manifest.CreatedUtc.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture);
            OfflineBar.Message = Strings.Format("Results_FromOfflineFolder", offline.Folder, date);
        }

        OfflineBar.IsOpen = fromFolder;
    }
}
