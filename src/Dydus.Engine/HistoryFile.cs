using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// The install history on disk: every added entry is saved at once, and an install is noted before it starts
/// (<see cref="BeginInstall"/>), so also one that a crash cut off has its entry and its way back.
/// </summary>
public sealed class HistoryFile
{
    /// <summary>History message (or its start) of an install during which DYDUŚ or Windows stopped.</summary>
    public const string InterruptedReason = "DYDUŚ or Windows stopped during this install";

    private readonly Func<string?> _session;
    private string? _run;

    /// <summary>The note of an install that was cut off is still on the disk; the next save makes it unneeded.</summary>
    private bool _hasOldNote;

    /// <summary>The note of the install that runs now with the entries that are not recorded yet, see <see cref="BeginInstall"/>.</summary>
    private (List<HistoryEntry> Open, FileStream File)? _note;

    private HistoryFile(string path, InstallHistory history, Func<string?> session)
    {
        Path = path;
        Current = history;
        _session = session;
    }

    public string Path { get; }

    public InstallHistory Current { get; private set; }

    private string NotePath => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "installing.json");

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
            var file = new HistoryFile(path, InstallHistory.Load(path), WindowsSession.Mark);
            file.ReadInterrupted(DeviceScanner.Scan);
            return file;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return null;
        }
    }

    /// <summary>The history at <paramref name="path"/>, without the folder checks of <see cref="TryOpen"/>: for tests.</summary>
    internal static HistoryFile OpenUnchecked(string path, Func<IReadOnlyList<Device>>? scan = null, Func<string?>? session = null)
    {
        var file = new HistoryFile(path, InstallHistory.Load(path), session ?? (() => null));
        file.ReadInterrupted(scan ?? (() => []));
        return file;
    }

    /// <summary>
    /// Adds and saves an entry. WHY the first entry's ID names the run: the file is opened once for each run (an update, a
    /// rollback), so everything added through this object belongs together.
    /// </summary>
    public void Add(HistoryEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string? session = PendingRestart.Asked(entry) ? _session() : null;
        Save(Current.Add(entry with { Run = _run ?? entry.Id, Session = session }));
        NoteRestart(session, newRun: _run is null);
        _run ??= entry.Id;
        LeftAlone(entry.Id);
    }

    /// <summary>
    /// The install that <see cref="BeginInstall"/> noted did not touch the device of the entry with this ID, so that one is not
    /// added. The note goes with the last of its entries.
    /// </summary>
    public void LeftAlone(string entryId)
    {
        if (_note is { } note && note.Open.RemoveAll(e => e.Id == entryId) > 0 && note.Open.Count == 0)
        {
            _note = null;
            note.File.Dispose();
            DeleteNote();
        }
    }

    /// <summary>
    /// Notes on the disk that the install of <paramref name="entries"/> (one package, on one or more devices) starts now;
    /// <see cref="Add"/> of the entries with the same IDs, or <see cref="LeftAlone"/>, ends it. WHY: the driver's backup is made before the install and the entry written after it, so a crash in
    /// between left a changed driver that the history knew nothing about, with no way back. Entries of an install before it that
    /// are not recorded yet stay in the note. WHY: the second of two AMD cards gets its entry only after the HDMI audio went in.
    /// </summary>
    /// <exception cref="IOException">The note can't be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The note can't be written.</exception>
    public void BeginInstall(params IReadOnlyList<HistoryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (_hasOldNote)
        {
            Save(Current);
        }

        IReadOnlyList<HistoryEntry> open = [.. _note?.Open ?? [], .. entries.Select(e => e with { Run = _run ?? entries[0].Id })];
        _note?.File.Dispose();

        // WHY kept open: that is how a reader tells an install that runs now from one that was cut off.
        var note = new FileStream(NotePath, FileMode.Create, FileAccess.Write, FileShare.Read);
        try
        {
            note.Write(Encoding.UTF8.GetBytes((InstallHistory.Empty with { Entries = open }).Serialize()));
            note.Flush(flushToDisk: true);
        }
        catch
        {
            note.Dispose();
            throw;
        }

        _note = ([.. open], note);
    }

    /// <summary>
    /// Notes for the next start that something waits for a restart, unless it is noted already. WHY every new run takes back
    /// what the one before allowed to go on by itself: it may have changed what the user wants (a rollback, a restore from a
    /// backup). A finished run from a scan's results allows it again (<see cref="AfterRestart.Remember"/>).
    /// </summary>
    private void NoteRestart(string? session, bool newRun)
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, "restart.json");
        var note = RestartNote.Load(path);
        var next = session is not null && note?.Session != session ? new RestartNote(session, Continue: false, LeftOut: null, WithoutRestorePoint: false)
            : newRun && note is not null ? note with { Continue = false, LeftOut = null }
            : note;
        if (next is null || next == note)
        {
            return;
        }

        try
        {
            next.Save(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only the summary after the restart is lost.
        }
    }

    private void Save(InstallHistory next)
    {
        next.Save(Path);
        Current = next;
        if (_hasOldNote)
        {
            _hasOldNote = false;
            DeleteNote();
        }
    }

    /// <summary>
    /// Adds the entry of an install that was cut off. WHY not saved here: the history is also opened only to look at it,
    /// also while a run of another process writes it; the next run saves it.
    /// </summary>
    private void ReadInterrupted(Func<IReadOnlyList<Device>> scan)
    {
        IReadOnlyList<HistoryEntry> cutOff = [];
        try
        {
            using var note = new FileStream(NotePath, FileMode.Open, FileAccess.Read, FileShare.None);
            if (note.Length <= InstallHistory.MaxFileBytes)
            {
                using var reader = new StreamReader(note, Encoding.UTF8);
                cutOff = InstallHistory.Deserialize(reader.ReadToEnd()).Entries;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            // Cut off while the note was written: that install had not started yet.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // None there (the usual case), or an install runs now and will write its entry itself.
            return;
        }

        _hasOldNote = true;
        cutOff = [.. cutOff.Where(c => !Current.Entries.Any(e => e.Id == c.Id))];
        if (cutOff.Count == 0)
        {
            return;
        }

        IReadOnlyList<Device> now;
        try
        {
            now = scan();
        }
        catch (Win32Exception)
        {
            now = [];
        }

        Current = Current with { Entries = [.. Current.Entries, .. cutOff.Select(e => AfterInterruption(e, now))] };
    }

    /// <summary>
    /// What came of an install that was cut off, from the devices as they are now. Installed only when the device runs the
    /// driver that was going in: any other change was not this install's.
    /// </summary>
    internal static HistoryEntry AfterInterruption(HistoryEntry started, IReadOnlyList<Device> now)
    {
        var driver = now.FirstOrDefault(d => string.Equals(d.InstanceId, started.DeviceInstanceId, StringComparison.OrdinalIgnoreCase))?.Driver;
        var version = DriverVersion.ParseOrNull(driver?.Version);

        // WHY "newer" for one without a version: a graphics card maker's package names only its release beforehand.
        bool isIn = version is not null
            && (DriverVersion.ParseOrNull(started.New.Version) is { } wanted
                ? version == wanted && version != DriverVersion.ParseOrNull(started.Old.Version)
                : DriverVersion.ParseOrNull(started.Old.Version) is not { } old || version > old);
        return isIn
            ? started with
            {
                Result = InstallResult.Installed,
                New = started.New with { Version = driver!.Version, Date = driver.Date, Provider = driver.Provider, InfName = driver.InfPath },
                Message = InterruptedReason,
            }
            : started with { Result = InstallResult.Failed, Message = InterruptedReason };
    }

    /// <summary>WHY a failure is ignored: a note whose entry is in the history is skipped by its ID.</summary>
    private void DeleteNote()
    {
        try
        {
            File.Delete(NotePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
