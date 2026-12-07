using System.Globalization;
using Dydus.Core.Settings;

namespace Dydus.Core.Background;

/// <summary>The text of one notification: its lines and button captions, in the order the buttons show.</summary>
public sealed record NotificationContent(string Title, string Body, IReadOnlyList<string> Buttons);

/// <summary>
/// The background check's notifications in English or Polish. WHY here and not in resource files: the notifier has
/// no UI framework to load them, and these few strings are easier to test as code.
/// </summary>
public sealed class NotificationText
{
    /// <summary>How many device names the driver notification lists before "and N more".</summary>
    public const int ListedNames = 3;

    private readonly bool _polish;

    private NotificationText(bool polish) => _polish = polish;

    public static NotificationText English { get; } = new(polish: false);

    public static NotificationText Polish { get; } = new(polish: true);

    /// <summary>
    /// The language the app's setting picks, with <paramref name="windowsLanguage"/> deciding for
    /// <see cref="UiLanguage.Windows"/> (the same rule as the app: Polish only when Windows is Polish).
    /// </summary>
    public static NotificationText For(UiLanguage language, CultureInfo windowsLanguage)
    {
        ArgumentNullException.ThrowIfNull(windowsLanguage);
        return language switch
        {
            UiLanguage.English => English,
            UiLanguage.Polish => Polish,
            _ => windowsLanguage.TwoLetterISOLanguageName == "pl" ? Polish : English,
        };
    }

    /// <summary>Buttons: Install now, Skip this version / Skip these versions.</summary>
    public NotificationContent Drivers(IReadOnlyList<FoundUpdate> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        if (updates.Count == 0)
        {
            throw new ArgumentException("No updates to notify.", nameof(updates));
        }

        int count = updates.Count;
        string names = string.Join(", ", updates.Take(ListedNames).Select(u => u.DeviceName));
        int more = count - Math.Min(count, ListedNames);
        string body = more == 0 ? names : _polish ? $"{names} i jeszcze {more}" : $"{names} and {more} more";
        string title = (_polish, count) switch
        {
            (true, 1) => "Dostępna aktualizacja sterownika",
            (true, _) => $"Dostępne aktualizacje sterowników: {count}",
            (false, 1) => "Driver update available",
            (false, _) => $"{count} driver updates available",
        };
        string skip = (_polish, count) switch
        {
            (true, 1) => "Pomiń tę wersję",
            (true, _) => "Pomiń te wersje",
            (false, 1) => "Skip this version",
            (false, _) => "Skip these versions",
        };
        return new NotificationContent(title, body, [InstallNow, skip]);
    }

    /// <summary>Buttons: Install now, Skip this version, Ignore.</summary>
    public NotificationContent GraphicsCard(FoundUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return _polish
            ? new NotificationContent("Dostępna aktualizacja sterownika karty graficznej", $"{update.DeviceName}: wersja {update.Version}", [InstallNow, "Pomiń tę wersję", "Ignoruj"])
            : new NotificationContent("Graphics card driver update available", $"{update.DeviceName}: version {update.Version}", [InstallNow, "Skip this version", "Ignore"]);
    }

    /// <summary>Buttons: Open release page, Skip this version, Never notify.</summary>
    public NotificationContent Release(AppVersion latest, AppVersion running)
    {
        ArgumentNullException.ThrowIfNull(latest);
        ArgumentNullException.ThrowIfNull(running);
        return _polish
            ? new NotificationContent($"Dostępna nowa wersja {ProductInfo.Name}: {latest}", $"Masz wersję {running}.", ["Otwórz stronę wydania", "Pomiń tę wersję", "Nigdy nie powiadamiaj"])
            : new NotificationContent($"{ProductInfo.Name} {latest} is available", $"You have version {running}.", ["Open release page", "Skip this version", "Never notify"]);
    }

    private string InstallNow => _polish ? "Zainstaluj teraz" : "Install now";
}
