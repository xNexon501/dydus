using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Dydus.Windows;

/// <summary>Windows' own message box, for an app that can't open its window.</summary>
public static class StartError
{
    public static void Show(string title, string text) =>
        PInvoke.MessageBox(HWND.Null, text, title, MESSAGEBOX_STYLE.MB_OK | MESSAGEBOX_STYLE.MB_ICONERROR | MESSAGEBOX_STYLE.MB_SETFOREGROUND);
}
