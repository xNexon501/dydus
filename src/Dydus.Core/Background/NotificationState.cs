using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dydus.Core.Settings;

namespace Dydus.Core.Background;

public enum FoundKind
{
    /// <summary>A regular driver (Drivers tab).</summary>
    Driver,

    /// <summary>A graphics card driver from its vendor (Graphics card tab).</summary>
    GraphicsCard,
}

/// <summary>An update the background check found.</summary>
/// <param name="DeviceInstanceId">The device it is for.</param>
/// <param name="DeviceName">Shown in the notification and in the settings list.</param>
/// <param name="Version">The offered version, as the app shows it.</param>
public sealed record FoundUpdate(FoundKind Kind, string DeviceInstanceId, string DeviceName, string Version);

/// <summary>What the notifications show: regular drivers together, each graphics card on its own.</summary>
public sealed record NotificationPlan(IReadOnlyList<FoundUpdate> Drivers, IReadOnlyList<FoundUpdate> GraphicsCards)
{
    public bool IsEmpty => Drivers.Count == 0 && GraphicsCards.Count == 0;
}

/// <summary>
/// The background check's own file: the "Skip" and "Ignore" choices made on notifications and what the last check
/// notified. WHY a file of its own, in the user's profile: the notifier runs without admin rights and can't read or
/// write the app's settings (an admin-only folder). Nothing in it can widen what the app installs: the rules only
/// hide notifications, and the found list only checks rows of the app's own check results.
/// </summary>
/// <param name="Rules">Notification-only rules: a device (Version null) or one offered version on it.</param>
/// <param name="Found">What the last check notified, for "Show updates".</param>
/// <param name="SkippedRelease">"Skip this version" on the release notification: this DYDUŚ release is not notified
/// again (a newer one is).</param>
/// <param name="ReleaseNotificationsOff">"Never notify" on the release notification.</param>
/// <param name="Offline">The last check reached nothing, so that it found nothing says nothing. Missing in files written
/// before it existed.</param>
/// <param name="Incomplete">A source with drivers did not answer in the last check, so there may be more than it found.
/// Missing in files written before it existed.</param>
public sealed record NotificationState(
    int SchemaVersion,
    IReadOnlyList<IgnoredUpdate> Rules,
    IReadOnlyList<FoundUpdate> Found,
    string? SkippedRelease = null,
    bool ReleaseNotificationsOff = false,
    bool Offline = false,
    bool Incomplete = false)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>A few hundred short entries at most; anything bigger is not ours.</summary>
    public const long MaxFileBytes = 256 * 1024;

    private static readonly NotificationJsonContext _context = new(new JsonSerializerOptions(NotificationJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static NotificationState Default { get; } = new(CurrentSchemaVersion, [], []);

    /// <summary>
    /// What to notify out of <paramref name="found"/>: everything not hidden by the app's ignored updates
    /// (<paramref name="appIgnored"/>) or by a rule from a notification.
    /// </summary>
    public NotificationPlan Plan(IEnumerable<FoundUpdate> found, IEnumerable<IgnoredUpdate> appIgnored)
    {
        ArgumentNullException.ThrowIfNull(found);
        ArgumentNullException.ThrowIfNull(appIgnored);
        var rules = Rules.Concat(appIgnored).ToList();
        var shown = found.Where(u => !rules.Any(r => r.Matches(u.DeviceInstanceId, u.Version))).ToList();
        return new NotificationPlan(
            [.. shown.Where(u => u.Kind == FoundKind.Driver)],
            [.. shown.Where(u => u.Kind == FoundKind.GraphicsCard)]);
    }

    /// <summary>"Skip this version" / "Skip these versions": these versions are not notified again.</summary>
    public NotificationState Skip(IEnumerable<FoundUpdate> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        var rules = Rules;
        foreach (var update in updates)
        {
            rules = IgnoredUpdate.Add(rules, new IgnoredUpdate(update.DeviceInstanceId, update.DeviceName, update.Version));
        }

        return this with { Rules = rules };
    }

    /// <summary>"Ignore": nothing for this device is notified again.</summary>
    public NotificationState Ignore(FoundUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return this with { Rules = IgnoredUpdate.Add(Rules, new IgnoredUpdate(update.DeviceInstanceId, update.DeviceName, null)) };
    }

    /// <summary>
    /// Whether to notify the release <paramref name="latest"/> to a user running <paramref name="running"/>: on every
    /// check while it is newer, unless release notifications are off or the user skipped this release (or a newer one).
    /// </summary>
    public bool NotifiesRelease(AppVersion latest, AppVersion running)
    {
        ArgumentNullException.ThrowIfNull(latest);
        ArgumentNullException.ThrowIfNull(running);
        return !ReleaseNotificationsOff
            && latest.IsNewerThan(running)
            && (AppVersion.Parse(SkippedRelease) is not { } skipped || latest.IsNewerThan(skipped));
    }

    /// <summary>"Skip this version" on the release notification.</summary>
    public NotificationState SkipRelease(AppVersion release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return this with { SkippedRelease = release.ToString() };
    }

    /// <summary>"Undo" in Settings.</summary>
    public NotificationState StopIgnoring(IgnoredUpdate rule) => this with { Rules = IgnoredUpdate.Remove(Rules, rule) };

    public string Serialize() => JsonSerializer.Serialize(this, _context.NotificationState);

    /// <exception cref="InvalidDataException">Not a notification state file this version understands.</exception>
    /// <exception cref="JsonException">Not valid JSON.</exception>
    public static NotificationState Deserialize(string json)
    {
        var state = JsonSerializer.Deserialize(json, _context.NotificationState) ?? throw new InvalidDataException("The notification state file is empty.");
        if (state.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported notification state schema version {state.SchemaVersion}.");
        }

        // WHY so strict: the file is in a folder any process of the user can write to.
        if (state.Rules is null
            || state.Found is null
            || state.Rules.Any(r => r is null || string.IsNullOrEmpty(r.DeviceInstanceId) || r.DeviceName is null)
            || state.Found.Any(u => u is null
                || !Enum.IsDefined(u.Kind)
                || string.IsNullOrEmpty(u.DeviceInstanceId)
                || u.DeviceName is null
                || string.IsNullOrEmpty(u.Version))
            || (state.SkippedRelease is not null && AppVersion.Parse(state.SkippedRelease) is null))
        {
            throw new InvalidDataException("The notification state file has invalid values.");
        }

        return state;
    }

    /// <summary>The state in <paramref name="path"/>, or the default when the file doesn't exist yet.</summary>
    /// <exception cref="InvalidDataException">The file is too large or has invalid values.</exception>
    /// <exception cref="JsonException">Not valid JSON.</exception>
    public static NotificationState Load(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return Default;
        }

        return info.Length > MaxFileBytes
            ? throw new InvalidDataException($"'{path}' is larger than {MaxFileBytes} bytes, not a notification state file.")
            : Deserialize(File.ReadAllText(path));
    }

    /// <summary>Writes to a temporary file next to <paramref name="path"/> and replaces it, so a crash never leaves half a file.</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, Serialize());
        File.Move(temp, path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(NotificationState))]
internal sealed partial class NotificationJsonContext : JsonSerializerContext;
