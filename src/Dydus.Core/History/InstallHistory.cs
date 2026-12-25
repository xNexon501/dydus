using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dydus.Core.DriverPackages;

namespace Dydus.Core.History;

public enum InstallResult
{
    /// <summary>The new driver is active on the device.</summary>
    Installed,

    /// <summary>Installed, but Windows needs a restart before it is active.</summary>
    RebootRequired,

    /// <summary>Windows kept the current driver (it ranked the new one as not better).</summary>
    KeptCurrent,

    Failed,

    /// <summary>A rollback put the backed-up driver back.</summary>
    RolledBack,
}

/// <summary>A driver as recorded in the history: enough to show it and to find it again.</summary>
/// <param name="InfName">Published INF name (<c>oem23.inf</c>) or, for a new package, the INF file name in the package.</param>
/// <param name="Release">
/// The version as the driver's maker writes it, when Windows' number does not show it (AMD, e.g. <c>26.11.2</c>). Missing
/// in files written before it existed.
/// </param>
public sealed record HistoryDriver(string? Version, DateOnly? Date, string? Provider, string? InfName, string? Release = null);

/// <param name="Old">What it was before; null when there was no such value, so an undo deletes it.</param>
public sealed record HistoryValue(string Name, uint? Old, uint New);

/// <summary>An advanced option of a graphics card that was applied, or undone.</summary>
/// <param name="Option">
/// The <see cref="Gpu.GpuOption"/>. WHY text and not the enum: an option added later must not make the file unreadable for
/// an older version.
/// </param>
/// <param name="Values">The values that changed; empty for a part of the driver that was taken out.</param>
public sealed record HistoryOption(string Option, IReadOnlyList<HistoryValue> Values);

/// <summary>One install (or rollback) on one device.</summary>
/// <param name="Id">Short unique ID, also the backup folder name.</param>
/// <param name="BackupFolder">Folder under the backup root with a copy of the old package; null for inbox drivers (they stay in Windows).</param>
/// <param name="Addon">
/// Set when only add-ons (extension INFs) were installed on top of the device's driver: their names and versions.
/// <paramref name="New"/> is then the same driver as <paramref name="Old"/>. Missing in files written before it existed.
/// </param>
/// <param name="Source">Source and update ID of the new package, e.g. "Microsoft Update Catalog d3843c72-...".</param>
/// <param name="OfferedVersion">
/// The version the source listed, only when the package's own INF has another one (a PC maker's catalog). WHY kept: the
/// next check offers the package under this version again. Missing in files written before it existed.
/// </param>
/// <param name="Run">
/// The ID of the first entry of the run this one belongs to, so the history can show a run as one. Missing in files
/// written before it existed.
/// </param>
/// <param name="Kind">
/// The <see cref="Hardware.DeviceKind"/> of the device. A device that had no driver is named by it, as it only has its bus's
/// name ("Network Controller"). WHY text and not the enum: a kind added later must not make the file unreadable for an older
/// version. Missing when it says nothing, and in older files for every device that had a driver.
/// </param>
/// <param name="RestartNeeded">
/// True when an add-on that was installed works only after a restart, but <paramref name="Result"/> can't say it: another
/// add-on failed, or Windows kept the driver. Missing otherwise, and in files written before it existed.
/// </param>
/// <param name="Option">
/// Set when the entry is about an advanced option of a graphics card: the driver itself did not change, and
/// <paramref name="Old"/> and <paramref name="New"/> say nothing. Missing in files written before it existed.
/// </param>
/// <param name="Session">
/// Only when a restart of Windows is needed: the mark of the Windows that ran then, so that the restart is noticed also
/// when the clock was changed. Missing otherwise, and in files written before it existed.
/// </param>
/// <param name="Signer">
/// Who signed the package, as its certificate says it: only when DYDUŚ checked that signature right before the install.
/// Missing otherwise, and in files written before it existed.
/// </param>
/// <param name="UnusableIn">
/// Only when a maker's package was downloaded and then failed a check: the version of DYDUŚ that refused it. Missing otherwise, and
/// in files written before it existed.
/// </param>
public sealed record HistoryEntry(
    string Id,
    DateTimeOffset Time,
    string DeviceInstanceId,
    string DeviceName,
    string MatchedId,
    HistoryDriver Old,
    HistoryDriver New,
    string? BackupFolder,
    string Source,
    InstallResult Result,
    string? Message,
    long? RestorePoint,
    string? Addon = null,
    string? OfferedVersion = null,
    string? Run = null,
    string? Kind = null,
    bool? RestartNeeded = null,
    HistoryOption? Option = null,
    string? Session = null,
    string? Signer = null,
    string? UnusableIn = null)
{
    /// <summary>The entry is about the device's driver, not about an add-on or an option next to it.</summary>
    [JsonIgnore]
    public bool IsDriver => Addon is null && Option is null;

    /// <summary>The start of <see cref="Message"/> when Windows reported success and the device still has its old driver.</summary>
    public const string StillOldDriver = "Windows reported success, but the device still runs";

    /// <summary>
    /// The attempt showed that this driver does not get installed on the device as it is: Windows kept the current one, or
    /// said it installed the new one but still runs the old. WHY these and no other failure: a download or a missing device
    /// can go well next time, these end the same way every time.
    /// </summary>
    [JsonIgnore]
    public bool KeptOldDriver =>
        Result == InstallResult.KeptCurrent
        || (Result == InstallResult.Failed && Message?.StartsWith(StillOldDriver, StringComparison.Ordinal) == true);

    /// <summary>How long a package that failed a check is left out.</summary>
    public static readonly TimeSpan UnusableFor = TimeSpan.FromDays(7);

    /// <summary>
    /// This version of DYDUŚ could not use the package a few days ago. WHY left out for now: a maker can change how its packages are built or
    /// signed, and the offer would hide a driver of another source that goes in. WHY not for good: the maker may repair it, and a newer
    /// DYDUŚ may know the new kind.
    /// </summary>
    public bool IsUnusableNow(DateTimeOffset now) =>
        Result == InstallResult.Failed && UnusableIn == ProductInfo.Version && (now - Time).Duration() < UnusableFor;

    /// <summary>
    /// The attempt showed that the catalog update <paramref name="updateId"/> holds no driver for the device: only an add-on or
    /// firmware, or one that leaves this device out. WHY by update and not by version: a maker can give its driver and the add-on for it the
    /// same version.
    /// </summary>
    public bool WasNotForDevice(string updateId) =>
        Result == InstallResult.Failed
        && Message is { } why
        && (why.Contains(PackageCheck.AddonNotDriver, StringComparison.Ordinal) || why.Contains(PackageCheck.LeavesDeviceOut, StringComparison.Ordinal) || why.Contains(PackageCheck.FirmwareNotDriver, StringComparison.Ordinal))
        && Source.EndsWith(" " + updateId, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The install history file: every entry ever written, oldest first.</summary>
public sealed record InstallHistory(int SchemaVersion, IReadOnlyList<HistoryEntry> Entries)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>WHY a limit: the file is read by an elevated process; a huge file is not ours.</summary>
    public const long MaxFileBytes = 16 * 1024 * 1024;

    private const int SaveAttempts = 20;
    private static readonly TimeSpan _saveWait = TimeSpan.FromMilliseconds(50);

    private static readonly HistoryJsonContext _context = new(new JsonSerializerOptions(HistoryJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static InstallHistory Empty { get; } = new(CurrentSchemaVersion, []);

    public InstallHistory Add(HistoryEntry entry) => this with { Entries = [.. Entries, entry] };

    /// <summary>A new entry ID: time plus a counter, unique within this history.</summary>
    /// <param name="taken">IDs given out for entries that are not in the history yet.</param>
    public string NewId(DateTimeOffset now, IReadOnlyCollection<string>? taken = null)
    {
        string stem = now.UtcDateTime.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        for (int i = 1; ; i++)
        {
            string id = $"{stem}-{i}";
            if (!Entries.Any(e => e.Id == id) && taken?.Contains(id) != true)
            {
                return id;
            }
        }
    }

    public string Serialize() => JsonSerializer.Serialize(this, _context.InstallHistory);

    public static InstallHistory Deserialize(string json)
    {
        var history = JsonSerializer.Deserialize(json, _context.InstallHistory) ?? throw new InvalidDataException("The history file is empty.");
        return history.SchemaVersion == CurrentSchemaVersion
            ? history
            : throw new InvalidDataException($"Unsupported history schema version {history.SchemaVersion}.");
    }

    /// <summary>The history in <paramref name="path"/>, or an empty one when the file doesn't exist yet.</summary>
    public static InstallHistory Load(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return Empty;
        }

        return info.Length > MaxFileBytes
            ? throw new InvalidDataException($"'{path}' is larger than {MaxFileBytes} bytes, not a history file.")
            : Deserialize(File.ReadAllText(path));
    }

    /// <summary>Writes to a temporary file next to <paramref name="path"/> and replaces it, so a crash never leaves half a file.</summary>
    /// <remarks>
    /// WHY again for a second: the file can't be replaced while something reads it (a scan on another tab, an antivirus),
    /// and an install without its entry could not be rolled back.
    /// </remarks>
    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string temp = path + ".tmp";
        WriteThrough(temp, Serialize());
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < SaveAttempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(_saveWait);
            }
        }
    }

    /// <summary>
    /// Writes a file and waits until it is on the disk. WHY: a driver install can end in a crash of Windows, and a renamed
    /// file whose content was still in memory is empty after that.
    /// </summary>
    public static void WriteThrough(string path, string text)
    {
        using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        file.Write(System.Text.Encoding.UTF8.GetBytes(text));
        file.Flush(flushToDisk: true);
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(InstallHistory))]
internal sealed partial class HistoryJsonContext : JsonSerializerContext;
