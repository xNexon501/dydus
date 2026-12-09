using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace Dydus.App;

/// <summary>
/// Puts a web address on the clipboard. WHY copy instead of opening it: DYDUŚ runs as administrator, and a browser it
/// started would run as administrator too.
/// </summary>
internal static class ClipboardText
{
    /// <returns>Null when copied, else the reason it failed.</returns>
    public static string? TryCopy(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        try
        {
            Clipboard.SetContent(package);

            // WHY: without Flush the text belongs to this app and is gone once it closes, e.g. before it is pasted
            // into a browser.
            Clipboard.Flush();
            return null;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException)
        {
            // Another program may hold the clipboard open for a moment.
            return ex.Message;
        }
    }
}
