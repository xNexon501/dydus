using Dydus.Windows;

namespace Dydus.App;

/// <summary>Opens a web page in the user's browser (see <see cref="ShellLauncher"/>).</summary>
internal static class WebLinks
{
    /// <returns>Null when the browser was asked to open it, else what to tell the user; the address is on the clipboard then.</returns>
    public static async Task<string?> OpenAsync(Uri page) =>
        await ShellLauncher.OpenPageAsync(page) is null ? null : NotOpened(page, "Link");

    /// <summary>
    /// What to tell the user when a page did not open; the address is put on the clipboard. WHY without the reason: it is a
    /// technical one, and the address is what helps now.
    /// </summary>
    /// <param name="texts">Whose texts: "Link" (the browser) or "Store".</param>
    internal static string NotOpened(Uri page, string texts) =>
        Strings.Format(ClipboardText.TryCopy(page.AbsoluteUri) is null ? $"{texts}_Copied" : $"{texts}_NotOpened", page.AbsoluteUri);
}
