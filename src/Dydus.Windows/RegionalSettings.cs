using global::Windows.Win32;

namespace Dydus.Windows;

public static class RegionalSettings
{
    /// <summary>
    /// The list separator from the user's Region settings (<c>LOCALE_SLIST</c>, e.g. ";" for Polish), "," when Windows
    /// can't say. WHY from Windows and not .NET's culture data: Excel splits a CSV file's columns by this setting,
    /// including a separator the user changed by hand, and .NET may take its culture data from ICU instead.
    /// </summary>
    public static string ListSeparator()
    {
        // LOCALE_SLIST holds at most four characters including the terminating null.
        Span<char> buffer = stackalloc char[4];

        // null = LOCALE_NAME_USER_DEFAULT; without LOCALE_NOUSEROVERRIDE the user's own setting is returned.
        int length = PInvoke.GetLocaleInfoEx(null, PInvoke.LOCALE_SLIST, buffer);
        string separator = length > 1 ? new string(buffer[..(length - 1)]) : "";
        return separator.Length > 0 ? separator : ",";
    }
}
