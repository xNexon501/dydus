namespace Dydus.Core;

/// <summary>The units of file and memory sizes, the way Windows writes them in a language.</summary>
internal static class SizeUnits
{
    /// <param name="language">Two-letter code.</param>
    public static (string Kilobytes, string Megabytes, string Gigabytes) In(string language) =>
        language == "ru" ? ("КБ", "МБ", "ГБ") : ("KB", "MB", "GB");
}
