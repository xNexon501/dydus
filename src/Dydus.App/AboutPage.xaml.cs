using System.Globalization;
using Dydus.Core;
using Dydus.Core.Hardware;
using Dydus.Engine;
using Dydus.Sources;
using Dydus.Sources.AppUpdate;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Dydus.App;

/// <summary>One line of the system information list. The label is shown only on the first line of a group.</summary>
public sealed class InfoRow(string label, string value, bool startsGroup)
{
    public string Label { get; } = label;

    public string Value { get; } = value;

    public Thickness Spacing { get; } = startsGroup ? new Thickness(0, 6, 0, 0) : default;
}

/// <summary>The About tab: the app, its license and source, and what this PC is made of.</summary>
public sealed partial class AboutPage : Page
{
    private SystemReport? _report;
    private AppRelease? _release;
    private string? _releaseError;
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

    private async void OnLibrariesClick(object sender, RoutedEventArgs e)
    {
        var text = new ScrollViewer
        {
            MaxHeight = 420,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            Content = new TextBlock { Text = ProductInfo.ReadNotices(), IsTextSelectionEnabled = true, FontFamily = new FontFamily("Consolas"), FontSize = 12 },
        };
        await Dialogs.ShowAsync(Dialogs.Create(XamlRoot, Strings.Get("About_LibrariesTitle"), text, primary: null, secondary: null, close: Strings.Get("Dialog_Close")));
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
            Copy($"{ProductInfo.Name} {ProductInfo.Version}\r\n{_report.ToText()}" + (_releaseError is { } error ? $"\r\nUpdate check: {error}" : ""));
        }
    }

    private void OnOpenLinkClick(object sender, RoutedEventArgs e) => OpenPage(new Uri(ProductInfo.RepositoryUrl));

    /// <summary>
    /// Asks GitHub for the latest release, only on this click. WHY it ignores the notification's "Skip this version"
    /// and "Never notify": those stop notifications; here the user asks.
    /// </summary>
    private async void OnCheckReleaseClick(object sender, RoutedEventArgs e) => await CheckReleaseAsync();

    /// <summary>
    /// A click on the notification about a new DYDUŚ: the same check, and the question right after it. WHY checked again: the
    /// notification may be days old.
    /// </summary>
    internal async void OfferUpdate()
    {
        if (!CheckReleaseButton.IsEnabled || SetupRun.Running)
        {
            return;
        }

        await CheckReleaseAsync();
        if (_release is not null && AppUpdate.CanInstall)
        {
            await UpdateAsync();
        }
    }

    private async Task CheckReleaseAsync()
    {
        CheckReleaseButton.IsEnabled = false;
        ReleaseButtons.Visibility = Visibility.Collapsed;
        UpdateErrorBar.IsOpen = false;
        ReleaseText.Text = "";
        ToolTipService.SetToolTip(ReleaseText, null);
        ReleaseRing.IsActive = true;
        ReleaseRing.Visibility = Visibility.Visible;
        _release = null;
        _releaseError = null;
        try
        {
            var latest = await EngineCalls.Current.LatestRelease(CancellationToken.None);
            if (latest is null)
            {
                ReleaseText.Text = Strings.Get("About_ReleaseNone");
            }
            else if (latest.Version.IsNewerThan(BackgroundCheck.RunningVersion))
            {
                string date = latest.Published is { } published ? published.LocalDateTime.ToString("d", CultureInfo.CurrentCulture) : "?";
                ReleaseText.Text = Strings.Format("About_ReleaseAvailable", ProductInfo.Name, latest.Version, date);
                _release = latest;
                UpdateAppButton.Content = Strings.Format("About_UpdateTo", latest.Version);
                UpdateAppButton.Visibility = AppUpdate.CanInstall ? Visibility.Visible : Visibility.Collapsed;
                OpenReleaseButton.Content = Strings.Get(AppUpdate.CanInstall ? "AppUpdate_WhatsNew" : "AppUpdate_OpenPage");
                ReleaseButtons.Visibility = Visibility.Visible;
            }
            else
            {
                ReleaseText.Text = Strings.Get("About_ReleaseNewest");
            }
        }
        catch (SourceException ex)
        {
            // WHY the reason only as a tooltip and in the copied system information: it is a technical English one, for a bug report.
            _releaseError = ex.Message;
            ReleaseText.Text = SourceText.Answer(new SourceFailure("GitHub", SourceProblems.Of(ex)), await Task.Run(Connectivity.MayHaveInternet));
            ToolTipService.SetToolTip(ReleaseText, ex.Message);
        }
        finally
        {
            ReleaseRing.IsActive = false;
            ReleaseRing.Visibility = Visibility.Collapsed;
            CheckReleaseButton.IsEnabled = true;
        }
    }

    private void OnOpenReleaseClick(object sender, RoutedEventArgs e)
    {
        if (_release is { } release)
        {
            OpenPage(release.PageUrl);
        }
    }

    private async void OnUpdateAppClick(object sender, RoutedEventArgs e) => await UpdateAsync();

    private async Task UpdateAsync()
    {
        if (_release is not { } release || SetupRun.Running)
        {
            return;
        }

        string found = ReleaseText.Text;
        UpdateErrorBar.IsOpen = false;
        CheckReleaseButton.IsEnabled = UpdateAppButton.IsEnabled = false;
        string? error;
        try
        {
            error = await AppUpdate.RunAsync(XamlRoot, release, status =>
            {
                ReleaseText.Text = status.Text;
                UpdateProgress.Visibility = Visibility.Visible;
                UpdateProgress.IsIndeterminate = status.Done is null;
                UpdateProgress.Value = status.Done ?? 0;
            });
        }
        finally
        {
            CheckReleaseButton.IsEnabled = UpdateAppButton.IsEnabled = true;
            UpdateProgress.Visibility = Visibility.Collapsed;
            ReleaseText.Text = found;
        }

        if (error is not null)
        {
            UpdateErrorBar.Message = error;
            UpdateErrorBar.IsOpen = true;
        }
    }

    private async void OpenPage(Uri page)
    {
        if (await WebLinks.OpenAsync(page) is { } problem)
        {
            ShowError(problem);
        }
    }

    private void Copy(string text)
    {
        if (ClipboardText.TryCopy(text) is { } error)
        {
            ShowError(Strings.Format("About_CopyFailed", error));
        }
    }

    private void ShowError(string message)
    {
        ErrorBar.Title = Strings.Get("Error_Title");
        ErrorBar.Message = message;
        ErrorBar.IsOpen = true;
    }
}
