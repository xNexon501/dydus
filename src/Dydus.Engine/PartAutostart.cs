using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Dydus.Core.Gpu;
using Dydus.Windows;
using Microsoft.Win32;

namespace Dydus.Engine;

/// <summary>One user's autostart entry of an AMD part.</summary>
/// <param name="Sid">The user, by the name of their loaded registry hive.</param>
/// <param name="Command">The value under <c>Run</c>.</param>
/// <param name="Approved">Whether it is switched on in Task Manager (<c>StartupApproved\Run</c>); null when that says nothing.</param>
internal sealed record PartAutostartEntry(string Sid, string Command, byte[]? Approved);

/// <summary>
/// What an AMD part leaves behind when its package goes: the autostart entry of noise suppression, which AMD's INF does not
/// write and so does not delete, and empty folders. Seen on a PC with 26.12.1: the entry then points at a missing file, and
/// it does not come back with the part. So it is saved next to the part's copy, and an undo writes it back.
/// Only an entry that can't be saved stops the option, before anything is removed; the rest never fails it.
/// </summary>
internal static partial class PartAutostart
{
    private const string ValueName = "AMDNoiseSuppression";
    private const string CurrentVersion = @"Software\Microsoft\Windows\CurrentVersion\";
    private const string RunKey = CurrentVersion + "Run";
    private const string ApprovedKey = CurrentVersion + @"Explorer\StartupApproved\Run";
    private const string FileName = "dydus-autostart.json";
    private const int MaxFileBytes = 64 * 1024;

    /// <summary>WHY: any program of the user can write the value. A longer one is not AMD's, and saved it could make the file too big to read back.</summary>
    private const int MaxCommand = 1024;

    /// <summary>The part's own folder in <c>System32</c>; null when it has none.</summary>
    internal static string? FolderOf(AmdPart part) => part.Option switch
    {
        GpuOption.NoiseSuppressionOff => Path.Combine(Environment.SystemDirectory, "AMD", "ANR"),
        GpuOption.CrashDefenderOff => Path.Combine(Environment.SystemDirectory, "AMD", "amdfendr"),
        _ => null,
    };

    /// <summary>Copies the entries into the part's backup, before the part is removed.</summary>
    /// <returns>The saved ones, for <see cref="RemoveLeftovers"/>.</returns>
    /// <exception cref="IOException">They could not be saved.</exception>
    public static IReadOnlyList<PartAutostartEntry> Save(AmdPart part, string backupFolder)
    {
        if (part.Option != GpuOption.NoiseSuppressionOff)
        {
            return [];
        }

        var entries = Read(FolderOf(part)!);
        if (entries.Count > 0)
        {
            var folder = DriverBackup.OpenEntry(backupFolder) ?? throw new IOException("the backup folder is gone");
            File.WriteAllText(Path.Combine(folder.FullName, FileName), Serialize(entries));
        }

        return entries;
    }

    /// <summary>
    /// Copies the entries saved in an earlier backup into the new one. What <see cref="Save"/> finds in Windows after that takes
    /// their place. Best effort: without them only the autostart is missing after an undo.
    /// </summary>
    public static void Keep(AmdPart part, string from, string to)
    {
        if (part.Option != GpuOption.NoiseSuppressionOff)
        {
            return;
        }

        try
        {
            if (DriverBackup.OpenEntry(from) is { } earlier && DriverBackup.OpenEntry(to) is { } now && File.Exists(Path.Combine(earlier.FullName, FileName)))
            {
                File.Copy(Path.Combine(earlier.FullName, FileName), Path.Combine(now.FullName, FileName), overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // As above.
        }
    }

    /// <summary>
    /// After the part is gone: deletes the entries that point at a file that is not there any more, and the part's folder
    /// when it is empty. WHY only the saved entries: another user may have logged on since. WHY only empty and never with its content: whatever is still in it is not known to be the part's.
    /// </summary>
    public static void RemoveLeftovers(AmdPart part, IReadOnlyList<PartAutostartEntry> saved)
    {
        if (FolderOf(part) is not { } folder)
        {
            return;
        }

        try
        {
            if (part.Option == GpuOption.NoiseSuppressionOff)
            {
                foreach (var entry in Read(folder).Where(e => saved.Any(s => s.Sid == e.Sid && s.Command == e.Command) && !File.Exists(ProgramOf(e.Command, folder))))
                {
                    Delete(entry);
                }
            }

            var dir = new DirectoryInfo(folder);
            if (dir.Exists && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint) && !dir.EnumerateFileSystemInfos().Any())
            {
                dir.Delete(recursive: false);
            }
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex))
        {
            // It stays, as it would without DYDUŚ.
        }
    }

    /// <summary>
    /// Deletes the entries of noise suppression that point at a file that is not there. WHY without a backup, unlike
    /// <see cref="RemoveLeftovers"/>: AMD Software's MSI has just written them, on a PC without that part. Never throws.
    /// </summary>
    public static void RemoveDead()
    {
        string folder = Path.Combine(Environment.SystemDirectory, "AMD", "ANR");
        try
        {
            foreach (var entry in Read(folder).Where(e => !File.Exists(ProgramOf(e.Command, folder))))
            {
                Delete(entry);
            }
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex))
        {
            // It stays; Windows skips an entry whose program is missing.
        }
    }

    private static void Delete(PartAutostartEntry entry)
    {
        foreach (string name in (string[])[RunKey, ApprovedKey])
        {
            using var key = Registry.Users.OpenSubKey($@"{entry.Sid}\{name}", writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    /// <summary>Writes the saved entries back for the users who are logged on, where there is none now.</summary>
    public static void Restore(AmdPart part, string backupFolder)
    {
        if (part.Option != GpuOption.NoiseSuppressionOff)
        {
            return;
        }

        try
        {
            string path = Path.Combine(DriverBackup.OpenEntry(backupFolder)?.FullName ?? "", FileName);
            if (!File.Exists(path) || new FileInfo(path).Length > MaxFileBytes)
            {
                return;
            }

            // WHY only a command into the part's own folder: a changed file must not put another program into the autostart.
            foreach (var entry in Deserialize(File.ReadAllText(path)).Where(e => IsUser(e.Sid) && ProgramOf(e.Command, FolderOf(part)!) is not null))
            {
                using var run = Registry.Users.OpenSubKey($@"{entry.Sid}\{RunKey}", writable: true);
                if (run is null || run.GetValue(ValueName) is not null)
                {
                    continue;
                }

                run.SetValue(ValueName, entry.Command, RegistryValueKind.String);
                if (entry.Approved is { } approved)
                {
                    using var key = Registry.Users.OpenSubKey($@"{entry.Sid}\{ApprovedKey}", writable: true);
                    key?.SetValue(ValueName, approved, RegistryValueKind.Binary);
                }
            }
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex) || ex is JsonException)
        {
            // The part itself is back; AMD Software writes the entry again when noise suppression is switched on there.
        }
    }

    /// <summary>The entries of every logged-on user whose command starts a program in the part's folder.</summary>
    internal static IReadOnlyList<PartAutostartEntry> Read(string folder)
    {
        var entries = new List<PartAutostartEntry>();
        foreach (string sid in Registry.Users.GetSubKeyNames().Where(IsUser))
        {
            using var run = Registry.Users.OpenSubKey($@"{sid}\{RunKey}");
            if (run?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string command && ProgramOf(command, folder) is not null)
            {
                using var approved = Registry.Users.OpenSubKey($@"{sid}\{ApprovedKey}");
                entries.Add(new PartAutostartEntry(sid, command, approved?.GetValue(ValueName) as byte[]));
            }
        }

        return entries;
    }

    /// <summary>The program a command starts when it lies directly in <paramref name="folder"/>, else null.</summary>
    internal static string? ProgramOf(string command, string folder)
    {
        // The registry keeps a null character inside a text, and a path with one is an exception.
        if (command.Length > MaxCommand || command.Contains('\0', StringComparison.Ordinal))
        {
            return null;
        }

        string text = command.Trim();
        int end = text.StartsWith('"') ? text.IndexOf('"', 1) : text.Length;
        string program = end < 0 ? "" : text.StartsWith('"') ? text[1..end] : text;
        return program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && Path.IsPathFullyQualified(program)
            && string.Equals(Path.GetDirectoryName(Path.GetFullPath(program)), folder, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFullPath(program)
                : null;
    }

    internal static string Serialize(IReadOnlyList<PartAutostartEntry> entries) => JsonSerializer.Serialize(entries, PartAutostartJson.Default.IReadOnlyListPartAutostartEntry);

    internal static IReadOnlyList<PartAutostartEntry> Deserialize(string json) =>
        [.. (JsonSerializer.Deserialize(json, PartAutostartJson.Default.IReadOnlyListPartAutostartEntry) ?? []).Where(e => e is { Sid: not null, Command: not null })];

    /// <summary>A person's hive (local, domain or Entra ID account). WHY checked: the name becomes part of a registry path.</summary>
    internal static bool IsUser(string sid) => UserSid().IsMatch(sid);

    [GeneratedRegex(@"\AS-1-(5-21|12-1)(-[0-9]{1,10}){4}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UserSid();
}

// WHY metadata only: the generated fast writer turns a missing byte array into an empty one.
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(IReadOnlyList<PartAutostartEntry>))]
internal sealed partial class PartAutostartJson : JsonSerializerContext;
