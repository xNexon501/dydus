using Dydus.Core;
using Dydus.Core.Hardware;
using Dydus.Engine;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Storage.Pickers;

namespace Dydus.App;

/// <summary>"Save report" on the results screen: the last check's driver report, as text or CSV.</summary>
public sealed partial class DriversPage
{
    private async void OnSaveReportClick(object sender, RoutedEventArgs e)
    {
        if (_results is not { } results || Dialogs.AnyOpen || (_acerPack is not null && ReferenceEquals(_acerPack.Run, results.Run))
            || (_offline is not null && ReferenceEquals(_offline.Run, results.Run)))
        {
            return;
        }

        var created = DateTimeOffset.Now;
        var settings = AppConfig.Settings;
        string path;
        try
        {
            if (await ReportPicker(created).PickSaveFileAsync() is not { Path: { Length: > 0 } picked })
            {
                return;
            }

            path = picked;
            await Task.Run(() =>
            {
                var system = SystemReport.From(results.Dump.System, MachineInfoReader.Read(), results.Dump.Devices);
                var format = DriverReport.FormatFor(path);
                byte[] bytes = DriverReport.Create(format, results.Run, settings, system, created, RegionalSettings.ListSeparator());

                // WHY as the logged-on user: the app runs as administrator, and a folder on the chosen path can be
                // swapped for a link to a system folder after the dialog closed. The user's own rights refuse that.
                ShellUser.RunForChosenFile(() => File.WriteAllBytes(path, bytes));
            });
        }
        catch (Exception ex)
        {
            // WHY every exception: this is an async void click handler; anything escaping would end the app.
            ShowRunError(Strings.Format("Report_SaveFailed", ex.Message));
            return;
        }

        ReportBar.Message = Strings.Format("Report_Saved", path);
        ReportBar.IsOpen = true;
    }

    private FileSavePicker ReportPicker(DateTimeOffset created)
    {
        // WHY this picker: the older Windows.Storage.Pickers one does not open in an app running as administrator.
        return new FileSavePicker(XamlRoot.ContentIslandEnvironment.AppWindowId)
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = Path.GetFileNameWithoutExtension(DriverReport.DefaultFileName(created, ReportFormat.Text)),
            DefaultFileExtension = ".txt",
            FileTypeChoices =
            {
                { Strings.Get("Report_TextFile"), [".txt"] },
                { Strings.Get("Report_CsvFile"), [".csv"] },
            },
        };
    }
}
