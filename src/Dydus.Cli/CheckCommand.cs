using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dydus.Core;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Inf;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Sources.Realtek;
using Dydus.Sources.WindowsUpdate;
using Dydus.Windows;

namespace Dydus.Cli;

/// <summary><c>dydus check</c>: read-only update check. Never downloads or installs a driver.</summary>
internal static class CheckCommand
{
    private const int NameWidth = 44;

    /// <summary>Same relaxed escaping as dumps, so IDs like <c>VEN_8086&amp;DEV_</c> stay greppable.</summary>
    private static readonly CheckJsonContext _json = new(new JsonSerializerOptions(CheckJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static async Task<int> RunAsync(string[] options)
    {
        var json = false;
        var verbose = false;
        string? dumpPath = null;
        for (int i = 0; i < options.Length; i++)
        {
            switch (options[i])
            {
                case "--json":
                    json = true;
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                case "--from-dump" when i + 1 < options.Length && dumpPath is null:
                    dumpPath = options[++i];
                    break;
                default:
                    Console.Error.WriteLine($"Unknown option: {options[i]}. Run 'dydus --help' for usage.");
                    return 1;
            }
        }

        var (checkedRun, exitCode) = await RunCheckAsync(dumpPath, verbose).ConfigureAwait(false);
        if (checkedRun is not { } outcome)
        {
            return exitCode;
        }

        var (dump, platform, run, settings) = outcome;
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(ToReport(dump, dumpPath is not null, platform, run, settings), _json.CheckReport));
        }
        else
        {
            PrintReport(run, settings);
        }

        return run.WuaFailed || run.Results.Any(r => r.Error is not null) ? 3 : 0;
    }

    /// <summary>A finished check with what was checked and the settings it is shown with.</summary>
    private sealed record CheckOutcome(HardwareDump Dump, TargetPlatform Platform, CheckRun Run, AppSettings Settings);

    /// <summary>Scans this PC (or reads a dump) and runs the check, shared by <c>check</c> and <c>report</c>.</summary>
    /// <returns>The outcome, or null with the exit code when the check could not run or was cancelled.</returns>
    private static async Task<(CheckOutcome? Outcome, int ExitCode)> RunCheckAsync(string? dumpPath, bool verbose)
    {
        HardwareDump dump;
        try
        {
            dump = dumpPath is not null ? DumpSerializer.ReadFile(dumpPath) : UpdateChecker.TakeDump();
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        {
            Console.Error.WriteLine($"Error: cannot read the dump: {ex.Message}");
            return (null, 2);
        }

        if (TargetPlatform.FromSystemInfo(dump.System) is not { } platform)
        {
            Console.Error.WriteLine($"Error: unsupported architecture '{dump.System.Architecture}'.");
            return (null, 2);
        }

        using var cancel = new CancellationTokenSource();
        void OnCancelKey(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cancel.Cancel();
        }

        // WHY removed again in finally: the token source is disposed when this method returns, and a later Ctrl+C
        // (while the report is written) must not reach it.
        Console.CancelKeyPress += OnCancelKey;
        CheckRun run;
        try
        {
            // WHY only elevated: the history folder is admin-only; without it maker packages refused earlier are listed again.
            var history = dumpPath is null && Elevation.IsElevated() ? HistoryFile.TryOpen(out _)?.Current : null;
            run = await CheckAsync(dump, platform, fromDump: dumpPath is not null, history, Log(verbose), cancel.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine();
            Console.Error.WriteLine("Cancelled.");
            return (null, 130);
        }
        finally
        {
            Console.CancelKeyPress -= OnCancelKey;
        }

        // WHY not an error: a check installs nothing, and without admin rights the settings folder can't be opened.
        var settings = SettingsFile.Load(out string? settingsError);
        if (settingsError is not null)
        {
            Console.Error.WriteLine(Elevation.IsElevated()
                ? $"Warning: the settings could not be read ({settingsError}); ignored updates are listed as usual."
                : "Note: settings are read only in an administrator terminal; ignored updates are listed as usual.");
        }

        return (new CheckOutcome(dump, platform, run, settings), 0);
    }

    /// <summary><c>dydus report [&lt;file&gt;]</c>: runs the check and saves the driver report, CSV for a .csv file.</summary>
    public static async Task<int> ReportAsync(string[] options)
    {
        var verbose = false;
        string? path = null;
        foreach (string option in options)
        {
            if (option == "--verbose")
            {
                verbose = true;
            }
            else if (option.StartsWith('-') || path is not null)
            {
                Console.Error.WriteLine($"Unknown option: {option}. Run 'dydus --help' for usage.");
                return 1;
            }
            else
            {
                path = option;
            }
        }

        path = Path.GetFullPath(path ?? DriverReport.DefaultFileName(DateTimeOffset.Now, ReportFormat.Text));

        // WHY the file is created before the check: the check takes minutes, and a path that can't be written (an
        // administrator terminal starts in System32) must fail right away. CreateNew never overwrites a file. WHY as
        // the logged-on user: in an administrator terminal a folder on the path could be a link to a system folder.
        FileStream stream;
        try
        {
            stream = ShellUser.RunForChosenFile(() => new FileStream(path, FileMode.CreateNew, FileAccess.Write));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Error: cannot create {path}: {ex.Message}");
            Console.Error.WriteLine("Give a file in a folder you can write to, e.g. dydus report \"%USERPROFILE%\\Documents\\drivers.txt\"");
            return 2;
        }

        bool written = false;
        CheckOutcome outcome;
        try
        {
            var (checkedRun, exitCode) = await RunCheckAsync(null, verbose).ConfigureAwait(false);
            if (checkedRun is null)
            {
                return exitCode;
            }

            outcome = checkedRun;
            var system = SystemReport.From(outcome.Dump.System, MachineInfoReader.Read(), outcome.Dump.Devices);
            byte[] bytes = DriverReport.Create(
                DriverReport.FormatFor(path), outcome.Run, outcome.Settings, system, DateTimeOffset.Now, RegionalSettings.ListSeparator());
            stream.Write(bytes);
            written = true;
        }
        finally
        {
            stream.Dispose();
            if (!written)
            {
                // The empty file made above; nothing else is ever deleted here.
                try
                {
                    ShellUser.RunForChosenFile(() => File.Delete(path));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"Note: the empty file {path} could not be removed: {ex.Message}");
                }
            }
        }

        Console.WriteLine($"Saved the driver report ({(DriverReport.FormatFor(path) == ReportFormat.Csv ? "CSV" : "text")}) to {path}");
        Console.WriteLine("Read-only: no driver was installed and nothing was changed.");
        return outcome.Run.WuaFailed || outcome.Run.Results.Any(r => r.Error is not null) ? 3 : 0;
    }

    /// <summary>For --verbose: timestamped lines on stderr.</summary>
    internal static Action<string>? Log(bool verbose) => verbose
        ? message => Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss} {message}"))
        : null;

    /// <summary>The engine's check with its progress on stderr, shared by <c>check</c> and <c>update</c>.</summary>
    internal static Task<CheckRun> CheckAsync(
        HardwareDump dump, TargetPlatform platform, bool fromDump, InstallHistory? history, Action<string>? log, CancellationToken ct) =>
        UpdateChecker.CheckAsync(dump, platform, fromDump, graphicsCheckFollows: false, history, new SyncProgress<CheckEvent>(PrintProgress), log, ct);

    /// <summary>The AMD download's progress line is open (written with a carriage return, no line break yet).</summary>
    private static bool _amdProgressLine;

    private static void EndAmdProgressLine()
    {
        if (_amdProgressLine)
        {
            Console.Error.WriteLine();
            _amdProgressLine = false;
        }
    }

    private static void PrintProgress(CheckEvent e)
    {
        switch (e)
        {
            case WindowsUpdateStarted s:
                Console.Error.WriteLine($"Asking {WindowsUpdateSource.SourceName} about {s.DeviceCount} devices...");
                break;
            case WindowsUpdateFailed f:
                Console.Error.WriteLine($"Warning: {f.Message}");
                break;
            case OemCatalogStarted o:
                Console.Error.WriteLine($"Reading {o.Source}'s driver catalog for this PC model...");
                break;
            case OemCatalogFinished { Model: { } model } o:
                Console.Error.WriteLine($"{o.Source} catalog: {model}");
                break;
            case OemCatalogFailed f:
                Console.Error.WriteLine($"Warning: {f.Source} catalog failed: {f.Message}");
                break;
            case AmdChipsetStarted:
                Console.Error.WriteLine("Reading AMD's chipset package page...");
                break;
            case AmdChipsetUnpacking:
                EndAmdProgressLine();
                Console.Error.WriteLine("Unpacking AMD's chipset package (about a minute)...");
                break;
            case AmdChipsetDownloadProgressed { Progress: { TotalBytes: > 0 and { } total } d } when !Console.IsErrorRedirected:
                Console.Error.Write($"\rDownloading AMD's chipset package: {d.Bytes >> 20} of {total >> 20} MB");
                _amdProgressLine = true;
                break;
            case AmdChipsetFinished f:
                Console.Error.WriteLine($"AMD chipset package {f.Revision}: an update for {f.Offers} devices");
                break;
            case AmdChipsetFailed f:
                EndAmdProgressLine();
                Console.Error.WriteLine($"Warning: AMD chipset package failed: {f.Message}");
                break;
            case CatalogStarted s:
                Console.Error.WriteLine($"Checking up to {s.DeviceCount} devices in the {MicrosoftUpdateCatalogSource.SourceName} ({s.RequestsLeft} requests left in its limit)...");
                break;
            case CatalogProgressed p when !Console.IsErrorRedirected:
                Console.Error.Write($"\r{p.Done}/{p.Total}");
                break;
            case CatalogFinished when !Console.IsErrorRedirected:
                Console.Error.WriteLine();
                break;
        }
    }

    private static string StatusOf(DeviceResult r) => r.Status switch
    {
        DeviceStatus.Error => "error",
        DeviceStatus.UpdateAvailable => "update-available",
        DeviceStatus.NotChecked => "not-checked",
        DeviceStatus.UpToDate => "up-to-date",
        _ => "not-found",
    };

    internal static void PrintReport(CheckRun run, AppSettings settings)
    {
        var results = run.Results;
        var notes = run.Notes;
        var gpus = run.Gpus;
        var updates = results
            .Where(r => r.Check is { Status: UpdateStatus.UpdateAvailable })
            .OrderBy(r => r.Device.ClassDescription ?? r.Device.ClassName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.Device.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (updates.Count > 0)
        {
            Console.WriteLine("Updates available:");
            foreach (var r in updates)
            {
                var check = r.Check!;
                var offer = check.Best!;
                var installed = check.Device.Driver is { } d
                    ? $"{d.Version ?? "?"} ({Date(d.Date)})"
                    : "no driver";
                Console.WriteLine($" {Truncate(check.Device.DisplayName).PadRight(NameWidth)}  {installed} -> {offer.Candidate.Version} ({Date(offer.Candidate.Date)})");
                Console.WriteLine($"     {offer.Candidate.Title}, {offer.Candidate.Source}, update {offer.Candidate.Id}");
                if (check.ManualOnly)
                {
                    Console.WriteLine("     Storage controller: manual install only.");
                }

                if (settings.IgnoreRuleFor(check) is { } rule)
                {
                    Console.WriteLine(rule.Version is null ? "     Ignored (this device): 'update' leaves it out." : "     Ignored (this version): 'update' leaves it out.");
                }
            }

            Console.WriteLine();
        }

        var errors = results.Where(r => r.Error is not null).ToList();
        if (errors.Count > 0)
        {
            Console.WriteLine("Check failed for:");
            foreach (var r in errors)
            {
                Console.WriteLine($" {Truncate(r.Device.DisplayName).PadRight(NameWidth)}  {r.Error}");
            }

            Console.WriteLine();
        }

        foreach (string note in notes)
        {
            Console.WriteLine($"Note: {note}");
        }

        if (run.AcerPack is not null)
        {
            Console.WriteLine("Note: 'dydus acer' (administrator terminal) checks Acer's driver pack and offers the drivers in it that are newer.");
        }

        foreach (var realtek in run.RealtekLanNotes)
        {
            // WHY only a note: every download on realtek.com goes through a captcha, so DYDUŚ can't fetch it.
            Console.WriteLine($"Note: Realtek has a newer driver for {realtek.Device.DisplayName}: {realtek.Release.PackageVersion} ({Date(realtek.Release.Date)}), installed {realtek.InstalledVersion}. "
                + $"Realtek's site asks for a captcha, so get it yourself: {RealtekLanPage.PageUri.AbsoluteUri}, Windows, \"{RealtekLanPage.RowName(realtek.Release.Family)}\".");
        }

        if (gpus.Count > 0)
        {
            Console.WriteLine($"Graphics cards are updated only with their vendor's package, see 'dydus gpu': {string.Join(", ", gpus.Select(g => g.Device.DisplayName))}.");
        }

        if (run.GpuComponents.Count > 0)
        {
            Console.WriteLine($"Left out, part of a graphics card's driver package: {string.Join(", ", run.GpuComponents.Select(d => d.DisplayName))}.");
        }

        int upToDate = results.Count(r => StatusOf(r) == "up-to-date");
        int notFound = results.Count(r => StatusOf(r) == "not-found");
        int notChecked = results.Count(r => r.CatalogPending);
        int ignored = updates.Count(r => settings.IgnoreRuleFor(r.Check!) is not null);
        string ignoredText = ignored > 0 ? $" ({ignored} ignored)" : "";
        Console.WriteLine($"{results.Count} devices: {updates.Count} {(updates.Count == 1 ? "update" : "updates")}{ignoredText}, {upToDate} up to date, {notFound} no update offered, {errors.Count} failed.");
        if (notChecked > 0)
        {
            Console.WriteLine($"{notChecked} devices were not looked up in the {MicrosoftUpdateCatalogSource.SourceName} this time (it limits requests). Run the check again in 5 minutes to cover more of them.");
        }

        Console.WriteLine("Read-only check: nothing was downloaded or installed. Details: dydus check --json");
    }

    private static CheckReport ToReport(HardwareDump dump, bool fromDump, TargetPlatform platform, CheckRun run, AppSettings settings) => new()
    {
        CreatedUtc = DateTimeOffset.UtcNow,
        ToolVersion = ProductInfo.Version,
        FromDump = fromDump ? dump.CreatedUtc : null,
        Platform = $"{platform.Architecture} {platform.MajorVersion}.{platform.MinorVersion}.{platform.Build}",
        Notes = run.Notes.Count > 0 ? run.Notes : null,
        GraphicsCards = run.Gpus.Count > 0 ? [.. run.Gpus.Select(g => new GpuReport(g.Device.InstanceId, g.Device.DisplayName))] : null,
        GraphicsPackageComponents = run.GpuComponents.Count > 0 ? [.. run.GpuComponents.Select(d => new GpuReport(d.InstanceId, d.DisplayName))] : null,
        Devices = run.Results.Select(r => new DeviceReport
        {
            InstanceId = r.Device.InstanceId,
            Name = r.Device.DisplayName,
            ClassName = r.Device.ClassName,
            Status = StatusOf(r),
            Error = r.Error,
            ManualOnly = r.Check?.ManualOnly == true ? true : null,
            Ignored = r.Check is { } ic && settings.IgnoreRuleFor(ic) is not null ? true : null,
            Installed = r.Device.Driver is { } d
                ? new InstalledReport(d.Version, Date(d.Date), d.Provider, d.InfPath, d.MatchingDeviceId)
                : null,
            Offer = r.Check?.Best is { } o ? ToCandidateReport(o.Candidate, o.MatchedId, null) : null,
            Rejected = r.Check is { Rejected.Count: > 0 } c
                ? c.Rejected.Select(x => ToCandidateReport(x.Candidate, null, x.Reason.ToString())).ToList()
                : null,
        }).ToList(),
    };

    private static CandidateReport ToCandidateReport(DriverCandidate c, string? matchedId, string? reason) =>
        new(c.Source, c.Id, c.Title, c.Version.ToString(), Date(c.Date), c.Provider, matchedId, reason, c.SizeBytes);

    private static string Date(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "?";

    private static string Truncate(string name) =>
        name.Length > NameWidth ? string.Concat(name.AsSpan(0, NameWidth - 3), "...") : name;
}

internal sealed record CheckReport
{
    public required DateTimeOffset CreatedUtc { get; init; }

    public required string ToolVersion { get; init; }

    /// <summary>Creation time of the dump the check ran on, when it ran on a saved dump.</summary>
    public DateTimeOffset? FromDump { get; init; }

    public required string Platform { get; init; }

    /// <summary>Source failures and skipped offers that don't belong to a single device.</summary>
    public IReadOnlyList<string>? Notes { get; init; }

    /// <summary>Graphics cards left out of the check: <c>dydus gpu</c> checks them against their vendor's package.</summary>
    public IReadOnlyList<GpuReport>? GraphicsCards { get; init; }

    /// <summary>Devices whose driver ships in a graphics card's package (AMD Crash Defender, the card's HDMI audio ...), left out of the check.</summary>
    public IReadOnlyList<GpuReport>? GraphicsPackageComponents { get; init; }

    public required IReadOnlyList<DeviceReport> Devices { get; init; }
}

internal sealed record GpuReport(string InstanceId, string Name);

internal sealed record DeviceReport
{
    public required string InstanceId { get; init; }

    public required string Name { get; init; }

    public string? ClassName { get; init; }

    public required string Status { get; init; }

    public string? Error { get; init; }

    public bool? ManualOnly { get; init; }

    /// <summary>True when the settings ignore this update (the device or this version).</summary>
    public bool? Ignored { get; init; }

    public InstalledReport? Installed { get; init; }

    public CandidateReport? Offer { get; init; }

    public IReadOnlyList<CandidateReport>? Rejected { get; init; }
}

internal sealed record InstalledReport(string? Version, string Date, string? Provider, string? InfPath, string? MatchingDeviceId);

internal sealed record CandidateReport(
    string Source,
    string Id,
    string Title,
    string Version,
    string Date,
    string? Provider,
    string? MatchedId,
    string? RejectReason,
    long? SizeBytes);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CheckReport))]
internal sealed partial class CheckJsonContext : JsonSerializerContext;
