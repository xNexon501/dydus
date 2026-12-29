using System.Globalization;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Core.Background;

/// <summary>The text of one notification: its lines and button captions, in the order the buttons show.</summary>
public sealed record NotificationContent(string Title, string Body, IReadOnlyList<string> Buttons);

/// <summary>
/// The background check's notifications in every language of the app. WHY here and not in resource files: the notifier has
/// no UI framework to load them, and these few strings are easier to test as code.
/// </summary>
public sealed class NotificationText
{
    /// <summary>How many device names the driver notification lists before "and N more".</summary>
    public const int ListedNames = 3;

    /// <summary>The same words as the app's <c>KindName_</c> texts.</summary>
    private static readonly Dictionary<DeviceKind, (string English, string Polish, string Russian)> _kinds = new()
    {
        [DeviceKind.Network] = ("Network adapter", "Karta sieciowa", "Сетевой адаптер"),
        [DeviceKind.Bluetooth] = ("Bluetooth", "Bluetooth", "Bluetooth"),
        [DeviceKind.Graphics] = ("Graphics", "Grafika", "Видеокарта"),
        [DeviceKind.Audio] = ("Sound", "Dźwięk", "Звук"),
        [DeviceKind.Storage] = ("Storage controller", "Kontroler dysków", "Контроллер накопителей"),
        [DeviceKind.Usb] = ("USB", "USB", "USB"),
        [DeviceKind.System] = ("Chipset", "Chipset", "Чипсет"),
        [DeviceKind.Camera] = ("Camera", "Kamera", "Камера"),
        [DeviceKind.Scanner] = ("Scanner or camera", "Skaner lub kamera", "Сканер или камера"),
        [DeviceKind.Input] = ("Keyboard, mouse or controls", "Klawiatura, mysz lub sterowanie", "Клавиатура, мышь или управление"),
        [DeviceKind.Monitor] = ("Monitor", "Monitor", "Монитор"),
        [DeviceKind.Biometric] = ("Fingerprint or face sign-in", "Logowanie palcem lub twarzą", "Вход по отпечатку или лицу"),
        [DeviceKind.Firmware] = ("Firmware", "Firmware", "Встроенное ПО"),
        [DeviceKind.Processor] = ("Processor", "Procesor", "Процессор"),
        [DeviceKind.Ports] = ("COM or LPT port", "Port COM lub LPT", "Порт COM или LPT"),
        [DeviceKind.Component] = ("Software component", "Składnik programowy", "Программный компонент"),
        [DeviceKind.Extension] = ("Driver add-on", "Dodatek do sterownika", "Дополнение к драйверу"),
    };

    private readonly UiLanguage _language;

    private NotificationText(UiLanguage language) => _language = language;

    public static NotificationText English { get; } = new(UiLanguage.English);

    public static NotificationText Polish { get; } = new(UiLanguage.Polish);

    public static NotificationText Russian { get; } = new(UiLanguage.Russian);

    /// <summary>
    /// The language the app's setting picks, with <paramref name="windowsLanguage"/> deciding for
    /// <see cref="UiLanguage.Windows"/> (the same rule as the app).
    /// </summary>
    public static NotificationText For(UiLanguage language, CultureInfo windowsLanguage) => language.Shown(windowsLanguage) switch
    {
        UiLanguage.Polish => Polish,
        UiLanguage.Russian => Russian,
        _ => English,
    };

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
        string body = more == 0 ? names : Pick($"{names} and {more} more", $"{names} i jeszcze {more}", $"{names} и ещё {more}");
        string title = count == 1
            ? Pick("Driver update available", "Dostępna aktualizacja sterownika", "Доступно обновление драйвера")
            : Pick($"{count} driver updates available", $"Dostępne aktualizacje sterowników: {count}", $"Доступны обновления драйверов: {count}");
        string skip = count == 1 ? SkipThisVersion : Pick("Skip these versions", "Pomiń te wersje", "Пропустить эти версии");
        return new NotificationContent(title, body, [Show(count), skip]);
    }

    /// <summary>Buttons: Show update, Skip this version, Ignore.</summary>
    public NotificationContent GraphicsCard(FoundUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return new NotificationContent(
            Pick("Graphics card driver update available", "Dostępna aktualizacja sterownika karty graficznej", "Доступно обновление драйвера видеокарты"),
            $"{update.DeviceName}: {Pick("version", "wersja", "версия")} {update.Version}",
            [Show(1), SkipThisVersion, Pick("Ignore", "Ignoruj", "Игнорировать")]);
    }

    /// <summary>Buttons: Show update, Skip this version, Never notify.</summary>
    public NotificationContent Release(AppVersion latest, AppVersion running)
    {
        ArgumentNullException.ThrowIfNull(latest);
        ArgumentNullException.ThrowIfNull(running);
        return new NotificationContent(
            Pick($"{ProductInfo.Name} {latest} is available", $"Dostępna nowa wersja {ProductInfo.Name}: {latest}", $"Доступна новая версия {ProductInfo.Name}: {latest}"),
            Pick($"You have version {running}.", $"Masz wersję {running}.", $"У вас версия {running}."),
            [Show(1), SkipThisVersion, Pick("Never notify", "Nigdy nie powiadamiaj", "Никогда не уведомлять")]);
    }

    /// <summary>What to call a device in the notification, the same words as in the app's results.</summary>
    public string NameOf(DeviceNaming naming)
    {
        ArgumentNullException.ThrowIfNull(naming);
        string name = _kinds.TryGetValue(naming.Kind, out var kind) ? Pick(kind.English, kind.Polish, kind.Russian)
            : naming.Own ?? Pick("Unknown device", "Nieznane urządzenie", "Неизвестное устройство");
        return naming.Maker is null ? name : $"{name} ({naming.Maker})";
    }

    /// <summary>A graphics card without its maker's driver. WHY not its own name: Windows then calls it "Microsoft Basic Display Adapter".</summary>
    public string NamelessCard(string vendor) => Pick($"{vendor} graphics card", $"Karta graficzna {vendor}", $"Видеокарта {vendor}");

    private string SkipThisVersion => Pick("Skip this version", "Pomiń tę wersję", "Пропустить эту версию");

    /// <summary>WHY not "Install now": the click opens the app, which checks again, shows the updates and asks before it installs.</summary>
    private string Show(int count) => count == 1
        ? Pick("Show update", "Pokaż aktualizację", "Показать обновление")
        : Pick("Show updates", "Pokaż aktualizacje", "Показать обновления");

    private string Pick(string english, string polish, string russian) => _language switch
    {
        UiLanguage.Polish => polish,
        UiLanguage.Russian => russian,
        _ => english,
    };
}
