using Dydus.Core;

namespace Dydus.Engine;

/// <summary>
/// The background check's files in the user's profile (<c>%LOCALAPPDATA%\Dydus</c>). WHY there and not next to the
/// app's settings: the notifier runs without admin rights and can't open the admin-only folder. Nothing in these files
/// can change what the app installs: they only decide which notifications show.
/// </summary>
public static class BackgroundFiles
{
    /// <summary><c>%LOCALAPPDATA%\Dydus\background</c>.</summary>
    public static string Folder => Path.Combine(UserFolder, "background");

    /// <summary>
    /// A copy of the app's settings the app writes whenever it saves them (language, ignored updates, GPU channels,
    /// storage switch), because the notifier can't read the original.
    /// </summary>
    public static string Settings => Path.Combine(Folder, "settings.json");

    /// <summary>The notification rules and the last found list (<see cref="Core.Background.NotificationState"/>).</summary>
    public static string Notifications => Path.Combine(Folder, "notifications.json");

    /// <summary>The notifier's crash files. The app writes its own into its admin-only folder.</summary>
    public static string NotifierLogs => Path.Combine(UserFolder, "logs");

    private static string UserFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProductInfo.AsciiName);
}
