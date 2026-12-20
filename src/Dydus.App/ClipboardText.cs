using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace Dydus.App;

/// <summary>Puts text on the clipboard.</summary>
internal static class ClipboardText
{
    private const int Attempts = 5;

    /// <returns>Null when copied, else the reason it failed.</returns>
    public static string? TryCopy(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        for (int attempt = 1; ; attempt++)
        {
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
                // WHY again: another program (a clipboard history, a screenshot tool) holds the clipboard open for a moment.
                if (attempt < Attempts)
                {
                    Thread.Sleep(50);
                    continue;
                }

                // WHY the code: for a clipboard error Windows often has no text.
                return string.IsNullOrWhiteSpace(ex.Message) ? $"0x{ex.HResult:X8}" : ex.Message;
            }
        }
    }
}
