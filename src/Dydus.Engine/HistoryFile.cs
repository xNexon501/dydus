using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>The install history on disk: every added entry is saved at once, so a crash loses at most the current install.</summary>
public sealed class HistoryFile
{
    private string? _run;

    private HistoryFile(string path, InstallHistory history)
    {
        Path = path;
        Current = history;
    }

    public string Path { get; }

    public InstallHistory Current { get; private set; }

    /// <summary>
    /// Opens the history through <see cref="SecureDirectory.Ensure"/> (admin-only, not a link) and loads it.
    /// WHY checked: rollback installs whatever an entry points at, so the file must be one only admins could write.
    /// Null with <paramref name="error"/> set when the folder or the file can't be trusted or read.
    /// </summary>
    public static HistoryFile? TryOpen(out string? error)
    {
        error = null;
        try
        {
            string path = System.IO.Path.Combine(SecureDirectory.Ensure("history").FullName, "history.json");
            return new HistoryFile(path, InstallHistory.Load(path));
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>The history at <paramref name="path"/>, without the folder checks of <see cref="TryOpen"/>: for tests.</summary>
    internal static HistoryFile OpenUnchecked(string path) => new(path, InstallHistory.Load(path));

    /// <summary>
    /// Adds and saves an entry. WHY the first entry's ID names the run: the file is opened once for each run (an update, a
    /// rollback), so everything added through this object belongs together.
    /// </summary>
    public void Add(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var next = Current.Add(entry with { Run = _run ?? entry.Id });
        next.Save(Path);
        Current = next;
        _run ??= entry.Id;
    }
}
