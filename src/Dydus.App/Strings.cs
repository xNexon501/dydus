using System.Globalization;
using Dydus.Core;
using Dydus.Core.DriverPackages;
using Microsoft.Windows.ApplicationModel.Resources;

namespace Dydus.App;

/// <summary>UI strings from <c>Strings/&lt;language&gt;/Resources.resw</c>. XAML uses x:Uid for the same file.</summary>
internal static class Strings
{
    private static readonly ResourceLoader _loader = new();

    public static string Get(string key) => _loader.GetString(key) is { Length: > 0 } value ? value : key;

    /// <summary>Two-letter code of the language the texts are in.</summary>
    public static string Language => Get("Plural_Rule");

    /// <summary>
    /// The form of <paramref name="key"/> that goes with <paramref name="number"/> (<c>_One</c>, <c>_Few</c>, <c>_Many</c>),
    /// with the number as {0} and <paramref name="more"/> after it.
    /// </summary>
    public static string Count(string key, int number, params object[] more) =>
        Format($"{key}_{Plurals.Of(number, Language)}", [number, .. more]);

    /// <summary>For dates with the month in words: Windows' own formats when its language is the app's, else the app's language.</summary>
    public static CultureInfo Culture => Language is var language && CultureInfo.CurrentCulture.TwoLetterISOLanguageName == language
        ? CultureInfo.CurrentCulture
        : CultureInfo.GetCultureInfo(language switch { "pl" => "pl-PL", "ru" => "ru-RU", _ => "en-GB" });

    /// <summary>Bytes as "12.5 MB": the number the way Windows writes it, the unit in the app's language.</summary>
    public static string Size(long bytes) => StoreCleanup.FormatSize(bytes, CultureInfo.CurrentCulture, Language);

    public static string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, Get(key), args);
}
