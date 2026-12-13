using System.Globalization;
using Dydus.Core;
using Microsoft.Windows.ApplicationModel.Resources;

namespace Dydus.App;

/// <summary>UI strings from <c>Strings/&lt;language&gt;/Resources.resw</c>. XAML uses x:Uid for the same file.</summary>
internal static class Strings
{
    private static readonly ResourceLoader _loader = new();

    public static string Get(string key) => _loader.GetString(key) is { Length: > 0 } value ? value : key;

    /// <summary>
    /// The form of <paramref name="key"/> that goes with <paramref name="number"/> (<c>_One</c>, <c>_Few</c>, <c>_Many</c>),
    /// with the number as {0} and <paramref name="more"/> after it.
    /// </summary>
    public static string Count(string key, int number, params object[] more) =>
        Format($"{key}_{Plurals.Of(number, polish: Get("Plural_Rule") == "pl")}", [number, .. more]);

    /// <summary>For dates with the month in words: Windows' own formats when its language is the app's, else the app's language.</summary>
    public static CultureInfo Culture => Get("Plural_Rule") is var language && CultureInfo.CurrentCulture.TwoLetterISOLanguageName == language
        ? CultureInfo.CurrentCulture
        : CultureInfo.GetCultureInfo(language == "pl" ? "pl-PL" : "en-GB");

    public static string Format(string key, params object[] args) => string.Format(CultureInfo.CurrentCulture, Get(key), args);
}
