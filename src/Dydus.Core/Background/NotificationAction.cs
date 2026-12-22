using System.Security.Cryptography;
using System.Text;

namespace Dydus.Core.Background;

public enum NotificationActionKind
{
    /// <summary>"Show updates" (or a click on the body) on the driver notification.</summary>
    InstallDrivers,

    SkipDrivers,

    /// <summary>"Show updates" (or a click on the body) on a graphics card notification.</summary>
    InstallGraphicsCard,

    SkipGraphicsCard,

    IgnoreGraphicsCard,

    /// <summary>"Show update" (or a click on the body) on the notification about a new DYDUŚ.</summary>
    UpdateApp,

    SkipRelease,

    NeverNotifyRelease,
}

/// <summary>
/// What a click on a notification asks for, carried in the notification's arguments. Windows hands the arguments back
/// when it starts the notifier for the click. WHY only fixed words, a hex key and a version in them: Windows
/// percent-encodes separators inside values, and anything that could start the notifier can also make up arguments, so
/// they name a choice and are checked against the notifier's own file instead of carrying device IDs.
/// </summary>
/// <param name="Device">Graphics card actions: <see cref="DeviceKey"/> of the card's device instance ID.</param>
/// <param name="Release">"Skip this version" on the release notification: the release shown.</param>
public sealed record NotificationAction(NotificationActionKind Kind, string? Device = null, AppVersion? Release = null)
{
    public const string ActionArgument = "action";

    public const string DeviceArgument = "device";

    public const string VersionArgument = "version";

    /// <summary>Tag of the driver notification: a newer one replaces it.</summary>
    public const string DriversTag = "drivers";

    /// <summary>Tag of the release notification.</summary>
    public const string ReleaseTag = "release";

    private static readonly Dictionary<NotificationActionKind, string> _names = new()
    {
        [NotificationActionKind.InstallDrivers] = "install-drivers",
        [NotificationActionKind.SkipDrivers] = "skip-drivers",
        [NotificationActionKind.InstallGraphicsCard] = "install-graphics-card",
        [NotificationActionKind.SkipGraphicsCard] = "skip-graphics-card",
        [NotificationActionKind.IgnoreGraphicsCard] = "ignore-graphics-card",

        // WHY this word: notifications that DYDUŚ 0.7.1 and older left in the notification center still carry it.
        [NotificationActionKind.UpdateApp] = "open-release",
        [NotificationActionKind.SkipRelease] = "skip-release",
        [NotificationActionKind.NeverNotifyRelease] = "never-notify-release",
    };

    /// <summary>The arguments to put on the notification or button.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Arguments
    {
        get
        {
            var arguments = new List<KeyValuePair<string, string>> { new(ActionArgument, _names[Kind]) };
            if (Device is not null)
            {
                arguments.Add(new(DeviceArgument, Device));
            }

            if (Release is not null)
            {
                arguments.Add(new(VersionArgument, Release.ToString()));
            }

            return arguments;
        }
    }

    public static NotificationAction InstallGraphicsCard(FoundUpdate card) => ForCard(NotificationActionKind.InstallGraphicsCard, card);

    public static NotificationAction SkipGraphicsCard(FoundUpdate card) => ForCard(NotificationActionKind.SkipGraphicsCard, card);

    public static NotificationAction IgnoreGraphicsCard(FoundUpdate card) => ForCard(NotificationActionKind.IgnoreGraphicsCard, card);

    /// <summary>The action the arguments name, or null when they don't name a valid one.</summary>
    public static NotificationAction? Parse(IReadOnlyDictionary<string, string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (!arguments.TryGetValue(ActionArgument, out string? name)
            || _names.FirstOrDefault(n => n.Value == name) is not { Value: not null } found)
        {
            return null;
        }

        var kind = found.Key;
        switch (kind)
        {
            case NotificationActionKind.InstallGraphicsCard or NotificationActionKind.SkipGraphicsCard or NotificationActionKind.IgnoreGraphicsCard:
                return arguments.TryGetValue(DeviceArgument, out string? device) && IsDeviceKey(device)
                    ? new NotificationAction(kind, device)
                    : null;
            case NotificationActionKind.SkipRelease:
                return arguments.TryGetValue(VersionArgument, out string? version) && AppVersion.Parse(version) is { IsPrerelease: false } release
                    ? new NotificationAction(kind, Release: release)
                    : null;
            default:
                return new NotificationAction(kind);
        }
    }

    /// <summary>
    /// A short stand-in for a device instance ID: the first 16 hex digits of the SHA-256 of its upper-case form (device
    /// IDs compare without case).
    /// </summary>
    public static string DeviceKey(string deviceInstanceId)
    {
        ArgumentNullException.ThrowIfNull(deviceInstanceId);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(deviceInstanceId.ToUpperInvariant()));
        return Convert.ToHexStringLower(hash, 0, 8);
    }

    /// <summary>Tag of a graphics card's notification (one per card, a newer one replaces it).</summary>
    public static string GraphicsCardTag(FoundUpdate card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return "gpu-" + DeviceKey(card.DeviceInstanceId);
    }

    /// <summary>The graphics card update in <paramref name="found"/> this action is for, or null (a notification from an older check).</summary>
    public FoundUpdate? CardIn(IEnumerable<FoundUpdate> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        return Device is null ? null : found.FirstOrDefault(u => u.Kind == FoundKind.GraphicsCard && DeviceKey(u.DeviceInstanceId) == Device);
    }

    private static NotificationAction ForCard(NotificationActionKind kind, FoundUpdate card)
    {
        ArgumentNullException.ThrowIfNull(card);
        return new NotificationAction(kind, DeviceKey(card.DeviceInstanceId));
    }

    private static bool IsDeviceKey(string text) =>
        text.Length == 16 && text.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
