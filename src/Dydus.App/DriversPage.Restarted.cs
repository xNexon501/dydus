using System.Globalization;
using Dydus.Core;
using Dydus.Core.DriverPackages;
using Dydus.Core.History;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;

namespace Dydus.App;

/// <summary>
/// The first start after a restart that drivers needed: one summary of what was done. When the restart was clicked in DYDUŚ,
/// it first checks once more and installs what could not go in before.
/// </summary>
public sealed partial class DriversPage
{
    /// <summary>How long the connection may take after the logon.</summary>
    private static readonly TimeSpan _internetWait = TimeSpan.FromSeconds(30);

    internal async void ShowAfterRestart(RestartSummary summary)
    {
        if (_updating || IsChecking || _results is not null)
        {
            return;
        }

        if (summary.Note is not { Continue: true, LeftOut: { } left })
        {
            ShowRestarted(summary, "");
            return;
        }

        // WHY the same limit as before any install, only without the question: nobody may be there to plug the charger in.
        if (PowerInfo.Battery() is (BatteryAdvice.TooLow, var percent))
        {
            ShowRestarted(summary, Strings.Format("Battery_TooLow", percent ?? 0));
            return;
        }

        ShowRestarted(summary, Strings.Get("Restarted_Checking"));
        await Task.Run(() => Connectivity.WaitForInternetAsync(_internetWait, CancellationToken.None));
        if (RestartedPanel.Visibility != Visibility.Visible || _updating || IsChecking)
        {
            // "Done", or the user started something else.
            return;
        }

        if (!await ScanAsync(tickFound: false) || _results is not { } results)
        {
            // Cancelled, or an error the page shows.
            ShowRestarted(summary, "");
            return;
        }

        if (results.Run.Offline)
        {
            ShowRestarted(summary, Strings.Get("Restarted_NotChecked"));
            return;
        }

        var leftOut = left.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in Rows.Where(r => r.IsSelected && r.Check!.Device.HardwareIds.Any(leftOut.Contains)))
        {
            row.IsSelected = false;
        }

        foreach (var card in CardRows.Where(r => r.IsSelected && r.Card!.Gpu.Device.HardwareIds.Any(leftOut.Contains)))
        {
            card.IsSelected = false;
        }

        if (Rows.Any(r => r.IsSelected) || CardRows.Any(r => r.IsSelected))
        {
            if (!await InstallTickedAsync(summary))
            {
                // Refused before it started; the page says why.
                ShowRestarted(summary, "");
            }
        }
        else
        {
            ShowRestarted(summary, Strings.Get("Restarted_Nothing"));
        }
    }

    /// <summary>Hardware IDs of what is offered but not ticked: it stays out after a restart too.</summary>
    /// <param name="onlyMissing">Also every update the run found at its end, which is not in the list yet.</param>
    private List<string> LeftOut(bool onlyMissing) =>
    [
        .. Rows.Where(r => r is { IsSelectable: true, IsSelected: false }).Select(r => r.Check!.Device)
            .Concat(CardRows.Where(r => !r.IsSelected).Select(r => r.Card!.Gpu.Device))
            .Concat(_results!.Run.Results.Where(r => onlyMissing && r.Status == DeviceStatus.UpdateAvailable && !UpdatePlanner.IsMissing(r.Device)).Select(r => r.Device))
            .Where(d => d.HardwareIds.Count > 0)
            .Select(d => d.HardwareIds[0])
            .Distinct(StringComparer.OrdinalIgnoreCase),
    ];

    private static int DoneCount(RestartSummary summary) =>
        summary.Entries.Count(e => e.Option is null && e.Result is InstallResult.Installed or InstallResult.RebootRequired);

    private async void ShowRestarted(RestartSummary summary, string detail)
    {
        int installed = DoneCount(summary);
        int undone = summary.Entries.Count(e => e.Option is null && e.Result == InstallResult.RolledBack);
        int failed = summary.Entries.Count(e => RunMarks.Of(e) == RunMark.Failed);
        var title = new List<string>();
        if (installed > 0)
        {
            title.Add(Strings.Count("Summary_All", installed));
        }

        if (undone > 0)
        {
            title.Add(Strings.Count("Restarted_Undone", undone));
        }

        RestartedTitle.Text = title.Count > 0 ? string.Join(", ", title)
            : Strings.Get(summary.Entries.Any(e => e.Option is not null) ? "Restarted_Options" : "Summary_Nothing");
        RestartedCount.Text = (installed + undone).ToString(CultureInfo.CurrentCulture);
        RestartedRing.Value = failed == 0 ? 100 : 100.0 * (installed + undone) / (installed + undone + failed);
        RestartedDetail.Text = string.Join('\n', new[] { failed > 0 ? Strings.Format("Restarted_Failed", failed) : "", detail }.Where(t => t.Length > 0));
        Show(RestartedPanel);
        FocusOn(RestartedDoneButton);
        try
        {
            var (count, bytes) = await Task.Run(EngineCalls.Current.FindOldPackages);
            if (count > 0)
            {
                RestartedOldText.Text = Strings.Format("Restarted_Old", count, StoreCleanup.FormatSize(bytes, CultureInfo.CurrentCulture));
                RestartedOld.Opacity = 1;
                RestartedCleanButton.IsEnabled = true;
            }
        }
        catch (Exception)
        {
            // WHY every exception: an async void method, and the old packages are only an extra here; the Tools tab says what
            // is wrong when they can't be read.
        }
    }

    private void OnRestartedCleanClick(object sender, RoutedEventArgs e)
    {
        ShowLastResults();
        OpenCleanupRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnRestartedDoneClick(object sender, RoutedEventArgs e) => ShowLastResults();
}
