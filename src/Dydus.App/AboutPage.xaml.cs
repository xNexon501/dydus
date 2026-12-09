using System.Globalization;
using System.Runtime.InteropServices;
using Dydus.Core;
using Dydus.Core.Hardware;
using Dydus.Core.Logging;
using Dydus.Engine;
using Dydus.Sources;
using Dydus.Sources.AppUpdate;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace Dydus.App;

/// <summary>One line of the system information list. The label is shown only on the first line of a group.</summary>
public sealed class InfoRow(string label, string value, bool startsGroup)
{
    public string Label { get; } = label;

    public string Value { get; } = value;

    public Thickness Spacing { get; } = startsGroup ? new Thickness(0, 6, 0, 0) : default;
}

/// <summary>One line of the logs list: when, what, how it ended.</summary>
public sealed class LogRow(LogFile file)
{
    public LogFile File { get; } = file;

    public string Time { get; } = file.Time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    public string Kind { get; } = Strings.Get(file.Kind switch
    {
        LogKind.Check => "Log_Check",
        LogKind.GraphicsCheck => "Log_GraphicsCheck",
        LogKind.Update => "Log_Update",
        LogKind.GraphicsUpdate => "Log_GraphicsUpdate",
        LogKind.Rollback => "Log_Rollback",
        LogKind.Cleanup => "Log_Cleanup",
        LogKind.Fix => "Log_Fix",
        _ => file.FromNotifier ? "Log_CrashNotifier" : "Log_Crash",
    });

    public string Result { get; } = file.Result switch
    {
        LogResult.Succeeded => Strings.Get("Log_Succeeded"),
        LogResult.Failed => Strings.Get("Log_Failed"),
        LogResult.Cancelled => Strings.Get("Log_Cancelled"),
        _ => "",
    };

    /// <summary>WHY: a list item's name for screen readers; without it they read the class name.</summary>
    public override string ToString() => Result.Length > 0 ? $"{Kind}, {Time}, {Result}" : $"{Kind}, {Time}";
}

/// <summary>The About tab: the app, its license and source, what this PC is made of, and the logs.</summary>
public sealed partial class AboutPage : Page
{
    private SystemReport? _report;
    private string? _releasePage;
    private bool _loading;

    public AboutPage()
    {
        InitializeComponent();
        AppName.Text = $"{ProductInfo.Name} {ProductInfo.Version}";
        LongName.Text = ProductInfo.LongName;
        RepositoryText.Text = ProductInfo.RepositoryUrl;
    }

    /// <summary>
    /// Reads the system information each time the tab is opened. WHY not at startup: nothing is read about the PC
    /// until the user asks; these are local reads only (registry, SetupAPI, kernel32), never the network. WHY every
    /// time: an update or rollback in this session changes the graphics driver shown and copied. The last report
    /// stays shown until the new one is read (and when reading fails).
    /// </summary>
    internal async void Load()
    {
        if (_loading)
        {
            return;
        }

        _loading = true;
        LoadLogs();
        LoadingRing.IsActive = true;
        LoadingRing.Visibility = Visibility.Visible;
        ErrorBar.IsOpen = false;
        try
        {
            _report = await Task.Run(() => SystemReport.From(SystemInfoReader.Read(), MachineInfoReader.Read(), DeviceScanner.Scan()));
            InfoList.ItemsSource = Rows(_report);
            CopyInfoButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            // WHY every exception: this runs from a tab switch without an await; anything escaping would end the app.
            // Opening the tab again tries again.
            ShowError(Strings.Format("About_ReadFailed", ex.Message));
        }
        finally
        {
            _loading = false;
            LoadingRing.IsActive = false;
            LoadingRing.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Lists the logs (local file names and headers only).</summary>
    private async void LoadLogs()
    {
        try
        {
            var files = await Task.Run(AppLogs.List);
            LogsList.ItemsSource = files.Select(f => new LogRow(f)).ToList();
            LogsEmptyText.Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError(Strings.Format("Log_ListFailed", ex.Message));
        }
    }

    /// <summary>Shows a log's text in a dialog, with buttons that copy the text or the file's path.</summary>
    private async void OnLogClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not LogRow row || Dialogs.AnyOpen)
        {
            return;
        }

        string text;
        try
        {
            text = await Task.Run(() => AppLogs.Read(row.File));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowError(Strings.Format("Log_ReadFailed", ex.Message));
            return;
        }

        var content = new ScrollViewer
        {
            MaxHeight = 520,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            Content = new TextBlock { Text = text, IsTextSelectionEnabled = true, FontFamily = new FontFamily("Consolas"), FontSize = 12 },
        };
        var dialog = Dialogs.Create(XamlRoot, $"{row.Kind}, {row.Time}", content, primary: Strings.Get("Details_Copy"), secondary: Strings.Get("Log_CopyPath"), close: Strings.Get("Dialog_Close"));

        // WHY wider than a usual dialog: log lines are long, and wrapping them makes a log hard to read.
        dialog.Resources["ContentDialogMaxWidth"] = 1000.0;
        var result = await Dialogs.ShowAsync(dialog);
        string? copy = result switch
        {
            ContentDialogResult.Primary => text,
            ContentDialogResult.Secondary => row.File.Path,
            _ => null,
        };
        if (copy is not null && ClipboardText.TryCopy(copy) is { } error)
        {
            ShowError(Strings.Format("Log_CopyFailed", error));
        }
    }

    private static List<InfoRow> Rows(SystemReport report)
    {
        var culture = CultureInfo.CurrentCulture;
        var rows = new List<InfoRow>();
        void Add(string labelKey, string? value) => Group(labelKey, value is null ? [] : [value]);
        void Group(string labelKey, IEnumerable<string> values)
        {
            bool first = true;
            foreach (var value in values.Where(v => !string.IsNullOrWhiteSpace(v)))
            {
                rows.Add(new InfoRow(first ? Strings.Get(labelKey) : string.Empty, value, first && rows.Count > 0));
                first = false;
            }
        }

        Add("About_Windows", Strings.Format("About_WindowsValue", Join(report.Windows, report.DisplayVersion), report.Build, report.Architecture));
        Add("About_Firmware", report.Firmware switch
        {
            FirmwareKind.Uefi => report.SecureBoot switch
            {
                true => "UEFI, " + Strings.Get("About_SecureBootOn"),
                false => "UEFI, " + Strings.Get("About_SecureBootOff"),
                null => "UEFI",
            },
            FirmwareKind.LegacyBios => "Legacy BIOS",
            _ => null,
        });
        Add("About_Computer", Join(report.Manufacturer, report.Model) is { Length: > 0 } computer
            ? report.IsLaptop is { } laptop ? $"{computer} ({Strings.Get(laptop ? "About_Laptop" : "About_Desktop")})" : computer
            : null);
        Add("About_Motherboard", report.Motherboard);
        Add("About_Bios", Join(Join(report.BiosVendor, report.BiosVersion), report.BiosDate is { } date ? $"({date.ToString("d", culture)})" : null));
        Add("About_Processor", report.Processors.Count == 0 ? null
            : report.Cores is { } cores && report.Threads is { } threads
            ? Strings.Format("About_ProcessorValue", string.Join(" + ", report.Processors), cores, threads)
            : string.Join(" + ", report.Processors));
        Add("About_Memory", (report.InstalledMemoryBytes, report.UsableMemoryBytes) switch
        {
            ({ } installed, { } usable) => Strings.Format("About_MemoryValue", SystemReport.FormatGigabytes(installed, culture), SystemReport.FormatGigabytes(usable, culture)),
            ({ } installed, null) => SystemReport.FormatGigabytes(installed, culture),
            (null, { } usable) => Strings.Format("About_MemoryUsable", SystemReport.FormatGigabytes(usable, culture)),
            _ => null,
        });
        Group("About_Graphics", report.Graphics.Select(g =>
            string.Join(", ", new[] { g.DriverVersion, g.DriverDate?.ToString("d", culture) }.OfType<string>()) is { Length: > 0 } driver
                ? Strings.Format("About_GraphicsValue", g.Name, driver)
                : g.Name));
        Group("About_Disks", report.Disks);
        Group("About_Network", report.Network);
        Group("About_Sound", report.Sound);
        return rows;
    }

    private static string Join(string? first, string? second) =>
        string.Join(' ', new[] { first, second }.Where(s => !string.IsNullOrWhiteSpace(s)));

    private void OnCopyInfoClick(object sender, RoutedEventArgs e)
    {
        if (_report is not null)
        {
            Copy($"{ProductInfo.Name} {ProductInfo.Version}\r\n{_report.ToText()}");
        }
    }

    private void OnCopyLinkClick(object sender, RoutedEventArgs e) => Copy(ProductInfo.RepositoryUrl);

    /// <summary>
    /// Asks GitHub for the latest release, only on this click. WHY it ignores the notification's "Skip this version"
    /// and "Never notify": those stop notifications; here the user asks.
    /// </summary>
    private async void OnCheckReleaseClick(object sender, RoutedEventArgs e)
    {
        CheckReleaseButton.IsEnabled = false;
        CopyReleaseButton.Visibility = Visibility.Collapsed;
        ReleaseText.Text = "";
        ReleaseRing.IsActive = true;
        ReleaseRing.Visibility = Visibility.Visible;
        _releasePage = null;
        try
        {
            using var source = new AppReleaseSource();
            var latest = await source.GetLatestAsync(CancellationToken.None);
            if (latest is null)
            {
                ReleaseText.Text = Strings.Get("About_ReleaseNone");
            }
            else if (latest.Version.IsNewerThan(BackgroundCheck.RunningVersion))
            {
                string date = latest.Published is { } published ? published.LocalDateTime.ToString("d", CultureInfo.CurrentCulture) : "?";
                ReleaseText.Text = Strings.Format("About_ReleaseAvailable", ProductInfo.Name, latest.Version, date);
                _releasePage = latest.PageUrl.AbsoluteUri;
                CopyReleaseButton.Visibility = Visibility.Visible;
            }
            else
            {
                ReleaseText.Text = Strings.Get("About_ReleaseNewest");
            }
        }
        catch (SourceException ex)
        {
            ReleaseText.Text = Strings.Format("About_ReleaseFailed", ex.Message);
        }
        finally
        {
            ReleaseRing.IsActive = false;
            ReleaseRing.Visibility = Visibility.Collapsed;
            CheckReleaseButton.IsEnabled = true;
        }
    }

    private void OnCopyReleaseClick(object sender, RoutedEventArgs e)
    {
        if (_releasePage is { } page)
        {
            Copy(page);
        }
    }

    private void Copy(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);

            // WHY: without Flush the text belongs to this app and is gone once it closes, e.g. before it is pasted
            // into a browser.
            Clipboard.Flush();
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            // Another program may hold the clipboard open for a moment.
            ShowError(Strings.Format("About_CopyFailed", ex.Message));
        }
    }

    private void ShowError(string message)
    {
        ErrorBar.Title = Strings.Get("Error_Title");
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }
}
