using System.Globalization;
using Dydus.Core.Background;
using Dydus.Core.Drivers;
using Dydus.Core.Hardware;
using Dydus.Core.Settings;

namespace Dydus.Core.Tests.Background;

public class NotificationTextTests
{
    private static FoundUpdate Driver(string name) => new(FoundKind.Driver, "PCI\\" + name, name, "1.0");

    private static readonly AppVersion _latest = new(0, 3, 0, []);
    private static readonly AppVersion _running = new(0, 2, 1, []);

    [Fact]
    public void For_FollowsTheAppSetting_WindowsLanguageOnlyForWindows()
    {
        var polishWindows = CultureInfo.GetCultureInfo("pl-PL");
        var englishWindows = CultureInfo.GetCultureInfo("en-US");
        var russianWindows = CultureInfo.GetCultureInfo("ru-RU");

        Assert.Same(NotificationText.Polish, NotificationText.For(UiLanguage.Windows, polishWindows));
        Assert.Same(NotificationText.Russian, NotificationText.For(UiLanguage.Windows, russianWindows));
        Assert.Same(NotificationText.English, NotificationText.For(UiLanguage.Windows, englishWindows));
        Assert.Same(NotificationText.English, NotificationText.For(UiLanguage.Windows, CultureInfo.GetCultureInfo("de-DE")));
        Assert.Same(NotificationText.English, NotificationText.For(UiLanguage.English, polishWindows));
        Assert.Same(NotificationText.English, NotificationText.For(UiLanguage.English, russianWindows));
        Assert.Same(NotificationText.Polish, NotificationText.For(UiLanguage.Polish, englishWindows));
        Assert.Same(NotificationText.Russian, NotificationText.For(UiLanguage.Russian, englishWindows));
    }

    [Fact]
    public void Drivers_One()
    {
        Assert.Equal(
            ["Driver update available", "Wi-Fi", "Show update", "Skip this version"],
            Flatten(NotificationText.English.Drivers([Driver("Wi-Fi")])));
        Assert.Equal(
            ["Dostępna aktualizacja sterownika", "Wi-Fi", "Pokaż aktualizację", "Pomiń tę wersję"],
            Flatten(NotificationText.Polish.Drivers([Driver("Wi-Fi")])));
        Assert.Equal(
            ["Доступно обновление драйвера", "Wi-Fi", "Показать обновление", "Пропустить эту версию"],
            Flatten(NotificationText.Russian.Drivers([Driver("Wi-Fi")])));
    }

    [Fact]
    public void Drivers_UpToThreeNames()
    {
        var english = NotificationText.English.Drivers([Driver("A"), Driver("B"), Driver("C")]);
        var polish = NotificationText.Polish.Drivers([Driver("A"), Driver("B"), Driver("C")]);
        var russian = NotificationText.Russian.Drivers([Driver("A"), Driver("B"), Driver("C")]);

        Assert.Equal("3 driver updates available", english.Title);
        Assert.Equal("A, B, C", english.Body);
        Assert.Equal(["Show updates", "Skip these versions"], english.Buttons);
        Assert.Equal("Dostępne aktualizacje sterowników: 3", polish.Title);
        Assert.Equal(["Pokaż aktualizacje", "Pomiń te wersje"], polish.Buttons);
        Assert.Equal("Доступны обновления драйверов: 3", russian.Title);
        Assert.Equal(["Показать обновления", "Пропустить эти версии"], russian.Buttons);
    }

    [Fact]
    public void Drivers_MoreThanThree_CountsTheRest()
    {
        FoundUpdate[] five = [Driver("A"), Driver("B"), Driver("C"), Driver("D"), Driver("E")];

        Assert.Equal("A, B, C and 2 more", NotificationText.English.Drivers(five).Body);
        Assert.Equal("A, B, C i jeszcze 2", NotificationText.Polish.Drivers(five).Body);
        Assert.Equal("A, B, C и ещё 2", NotificationText.Russian.Drivers(five).Body);
    }

    [Fact]
    public void Drivers_None_Throws() =>
        Assert.Throws<ArgumentException>(() => NotificationText.English.Drivers([]));

    [Fact]
    public void GraphicsCard()
    {
        var card = new FoundUpdate(FoundKind.GraphicsCard, "PCI\\VEN_10DE\\1", "NVIDIA GeForce RTX 4070", "591.44");

        Assert.Equal(
            ["Graphics card driver update available", "NVIDIA GeForce RTX 4070: version 591.44", "Show update", "Skip this version", "Ignore"],
            Flatten(NotificationText.English.GraphicsCard(card)));
        Assert.Equal(
            ["Dostępna aktualizacja sterownika karty graficznej", "NVIDIA GeForce RTX 4070: wersja 591.44", "Pokaż aktualizację", "Pomiń tę wersję", "Ignoruj"],
            Flatten(NotificationText.Polish.GraphicsCard(card)));
        Assert.Equal(
            ["Доступно обновление драйвера видеокарты", "NVIDIA GeForce RTX 4070: версия 591.44", "Показать обновление", "Пропустить эту версию", "Игнорировать"],
            Flatten(NotificationText.Russian.GraphicsCard(card)));
    }

    [Fact]
    public void Release()
    {
        Assert.Equal(
            ["DYDUŚ 0.3.0 is available", "You have version 0.2.1.", "Show update", "Skip this version", "Never notify"],
            Flatten(NotificationText.English.Release(_latest, _running)));
        Assert.Equal(
            ["Dostępna nowa wersja DYDUŚ: 0.3.0", "Masz wersję 0.2.1.", "Pokaż aktualizację", "Pomiń tę wersję", "Nigdy nie powiadamiaj"],
            Flatten(NotificationText.Polish.Release(_latest, _running)));
        Assert.Equal(
            ["Доступна новая версия DYDUŚ: 0.3.0", "У вас версия 0.2.1.", "Показать обновление", "Пропустить эту версию", "Никогда не уведомлять"],
            Flatten(NotificationText.Russian.Release(_latest, _running)));
    }

    [Fact]
    public void NoDashesInAnyText()
    {
        var card = new FoundUpdate(FoundKind.GraphicsCard, "PCI\\1", "GPU", "1.0");
        foreach (var text in new[] { NotificationText.English, NotificationText.Polish, NotificationText.Russian })
        {
            var all = Flatten(text.Drivers([Driver("A")]))
                .Concat(Flatten(text.Drivers([Driver("A"), Driver("B"), Driver("C"), Driver("D")])))
                .Concat(Flatten(text.GraphicsCard(card)))
                .Concat(Flatten(text.Release(_latest, _running)));
            Assert.DoesNotContain(all, s => s.Contains('—', StringComparison.Ordinal) || s.Contains('–', StringComparison.Ordinal));
        }
    }

    [Fact]
    public void NameOf_TheKindOfTheOfferedDriver_ElseWindowsName()
    {
        Assert.Equal("Network adapter (Intel)", NotificationText.English.NameOf(new DeviceNaming("Network Controller", DeviceKind.Network, "Intel")));
        Assert.Equal("Karta sieciowa (Intel)", NotificationText.Polish.NameOf(new DeviceNaming(null, DeviceKind.Network, "Intel")));
        Assert.Equal("Realtek Audio", NotificationText.Polish.NameOf(new DeviceNaming("Realtek Audio")));
        Assert.Equal("Unknown device (ELAN)", NotificationText.English.NameOf(new DeviceNaming(null, Maker: "ELAN")));
        Assert.Equal("Nieznane urządzenie", NotificationText.Polish.NameOf(new DeviceNaming(null)));
        Assert.Equal("Karta graficzna NVIDIA", NotificationText.Polish.NamelessCard("NVIDIA"));
        Assert.Equal("Сетевой адаптер (Intel)", NotificationText.Russian.NameOf(new DeviceNaming(null, DeviceKind.Network, "Intel")));
        Assert.Equal("Неизвестное устройство", NotificationText.Russian.NameOf(new DeviceNaming(null)));
        Assert.Equal("Видеокарта NVIDIA", NotificationText.Russian.NamelessCard("NVIDIA"));
    }

    [Fact]
    public void NameOf_HasWordsForEveryKind()
    {
        foreach (var kind in Enum.GetValues<DeviceKind>().Where(k => k != DeviceKind.Other))
        {
            Assert.NotEqual("Own", NotificationText.English.NameOf(new DeviceNaming("Own", kind)));
            Assert.NotEqual("Own", NotificationText.Polish.NameOf(new DeviceNaming("Own", kind)));
            Assert.NotEqual("Own", NotificationText.Russian.NameOf(new DeviceNaming("Own", kind)));
        }
    }

    private static string[] Flatten(NotificationContent content) => [content.Title, content.Body, .. content.Buttons];
}
