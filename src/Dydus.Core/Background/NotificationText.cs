using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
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

    /// <summary>The same words as the app's <c>KindName_</c> texts.</summary>
    private static readonly Dictionary<DeviceKind, (string English, string Polish)> _kinds = new()
    {
        [DeviceKind.Network] = ("Network adapter", "Karta sieciowa"),
        [DeviceKind.Bluetooth] = ("Bluetooth", "Bluetooth"),
        [DeviceKind.Graphics] = ("Graphics", "Grafika"),
        [DeviceKind.Audio] = ("Sound", "Dźwięk"),
        [DeviceKind.Storage] = ("Storage controller", "Kontroler dysków"),
        [DeviceKind.Usb] = ("USB", "USB"),
        [DeviceKind.System] = ("Chipset", "Chipset"),
        [DeviceKind.Camera] = ("Camera", "Kamera"),
        [DeviceKind.Scanner] = ("Scanner or camera", "Skaner lub kamera"),
        [DeviceKind.Input] = ("Keyboard, mouse or controls", "Klawiatura, mysz lub sterowanie"),
        [DeviceKind.Monitor] = ("Monitor", "Monitor"),
        [DeviceKind.Biometric] = ("Fingerprint or face sign-in", "Logowanie palcem lub twarzą"),
        [DeviceKind.Firmware] = ("Firmware", "Firmware"),
        [DeviceKind.Processor] = ("Processor", "Procesor"),
        [DeviceKind.Ports] = ("COM or LPT port", "Port COM lub LPT"),
        [DeviceKind.Component] = ("Software component", "Składnik programowy"),
        [DeviceKind.Extension] = ("Driver add-on", "Dodatek do sterownika"),
    };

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

    /// <summary>Buttons: Show updates, Skip this version / Skip these versions.</summary>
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
        return new NotificationContent(title, body, [Show(count), skip]);
    }

    /// <summary>Buttons: Show update, Skip this version, Ignore.</summary>
    public NotificationContent GraphicsCard(FoundUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return _polish
            ? new NotificationContent("Dostępna aktualizacja sterownika karty graficznej", $"{update.DeviceName}: wersja {update.Version}", [Show(1), "Pomiń tę wersję", "Ignoruj"])
            : new NotificationContent("Graphics card driver update available", $"{update.DeviceName}: version {update.Version}", [Show(1), "Skip this version", "Ignore"]);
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

    /// <summary>What to call a device in the notification, the same words as in the app's results.</summary>
    public string NameOf(DeviceNaming naming)
    {
        ArgumentNullException.ThrowIfNull(naming);
        string name = _kinds.TryGetValue(naming.Kind, out var kind) ? (_polish ? kind.Polish : kind.English)
            : naming.Own ?? (_polish ? "Nieznane urządzenie" : "Unknown device");
        return naming.Maker is null ? name : $"{name} ({naming.Maker})";
    }

    /// <summary>A graphics card without its maker's driver. WHY not its own name: Windows then calls it "Microsoft Basic Display Adapter".</summary>
    public string NamelessCard(string vendor) => _polish ? $"Karta graficzna {vendor}" : $"{vendor} graphics card";

    /// <summary>WHY not "Install now": the click opens the app, which checks again, shows the updates and asks before it installs.</summary>
    private string Show(int count) => (_polish, count) switch
    {
        (true, 1) => "Pokaż aktualizację",
        (true, _) => "Pokaż aktualizacje",
        (false, 1) => "Show update",
        (false, _) => "Show updates",
    };
}
