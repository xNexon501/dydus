using Dydus.Windows;

namespace Dydus.App;

/// <summary>Opens a web page in the user's browser (see <see cref="ShellLauncher"/>).</summary>
internal static class WebLinks
{
    /// <returns>Null when the browser was asked to open it, else what to tell the user; the address is on the clipboard then.</returns>
    public static async Task<string?> OpenAsync(Uri page)
    {
        if (await ShellLauncher.OpenPageAsync(page) is null)
        {
            return null;
        }

        // WHY without the reason: it is a technical one, and the address is what helps now.
        return Strings.Format(ClipboardText.TryCopy(page.AbsoluteUri) is null ? "Link_Copied" : "Link_NotOpened", page.AbsoluteUri);
    }
}
