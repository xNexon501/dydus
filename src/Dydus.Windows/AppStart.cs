using Windows.Win32;
using Windows.Win32.Foundation;

namespace Dydus.Windows;

/// <summary>Command line and window focus helpers for the app's own start (one window per user).</summary>
public static class AppStart
{
    /// <summary>
    /// Splits a command line the way Windows programs do (<c>CommandLineToArgvW</c>, the rules the C runtime and .NET
    /// use for <c>Main</c>'s arguments). An empty line gives no arguments (the API would return this exe's path).
    /// </summary>
    public static unsafe IReadOnlyList<string> SplitCommandLine(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return [];
        }

        PWSTR* argv = PInvoke.CommandLineToArgv(commandLine, out int count);
        if (argv is null)
        {
            return [];
        }

        try
        {
            var arguments = new string[count];
            for (int i = 0; i < count; i++)
            {
                arguments[i] = argv[i].ToString();
            }

            return arguments;
        }
        finally
        {
            PInvoke.LocalFree((HLOCAL)argv);
        }
    }

    /// <summary>
    /// Lets the process <paramref name="processId"/> bring its window to the front. WHY: Windows only lets the
    /// foreground process do that; this start (the user's click) is it, and passes the right on to the open window.
    /// </summary>
    public static void AllowForeground(uint processId) => PInvoke.AllowSetForegroundWindow(processId);

    /// <summary>Brings a window to the front (best effort: Windows may only flash its taskbar button).</summary>
    public static void BringToFront(nint window)
    {
        if (window != 0)
        {
            PInvoke.SetForegroundWindow((HWND)window);
        }
    }
}
