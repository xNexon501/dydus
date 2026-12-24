using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dydus.Core.History;

/// <summary>
/// What DYDUŚ has to know at its next start about drivers that needed a restart of Windows. Kept next to the history, in a
/// folder only administrators can write: with <see cref="Continue"/> the app installs drivers without another click.
/// </summary>
/// <param name="Session">The mark of the Windows that has to be restarted (<see cref="HistoryEntry.Session"/>).</param>
/// <param name="Continue">The user clicked the restart in DYDUŚ after a run that may go on by itself afterwards.</param>
/// <param name="LeftOut">
/// Hardware IDs of devices whose update the user did not tick: it stays that way after the restart. Null when that is not
/// known, because the last thing done was not a finished run from a scan's results; then nothing goes on by itself.
/// </param>
/// <param name="WithoutRestorePoint">The user chose to install without a restore point; the rest goes the same way.</param>
/// <param name="Clicked">When the restart was clicked.</param>
/// <param name="User">The SID of the user who was logged on then.</param>
/// <param name="OnlyMissing">
/// The user wanted missing drivers only, so no update goes in after the restart either, also not one that was not found before.
/// Missing in files written before it existed.
/// </param>
public sealed record RestartNote(string Session, bool Continue, IReadOnlyList<string>? LeftOut, bool WithoutRestorePoint, DateTimeOffset? Clicked = null, string? User = null, bool OnlyMissing = false)
{
    /// <summary>
    /// Whether the rest may be installed without a click now. WHY only for a while and only for that user: whoever opens
    /// DYDUŚ weeks later, or from another account, has not asked for anything.
    /// </summary>
    public bool MayContinue(DateTimeOffset now, string? user, TimeSpan lifetime) =>
        Continue && LeftOut is not null && Clicked is { } clicked && now >= clicked && now - clicked <= lifetime
        && User is not null && string.Equals(User, user, StringComparison.OrdinalIgnoreCase);

    /// <summary>WHY a limit: the file is read by an elevated process; a huge file is not ours.</summary>
    public const long MaxFileBytes = 1024 * 1024;

    /// <summary>The note in <paramref name="path"/>; null when there is none, or it can't be used.</summary>
    public static RestartNote? Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length <= MaxFileBytes ? JsonSerializer.Deserialize(File.ReadAllText(path), RestartNoteJsonContext.Default.RestartNote) : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // WHY no error: without it the next start is an ordinary one, and nothing may keep the app from starting.
            return null;
        }
    }

    public void Save(string path)
    {
        string temp = path + ".tmp";
        InstallHistory.WriteThrough(temp, JsonSerializer.Serialize(this, RestartNoteJsonContext.Default.RestartNote));
        File.Move(temp, path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RestartNote))]
internal sealed partial class RestartNoteJsonContext : JsonSerializerContext;
