using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using IServiceProvider = Windows.Win32.System.Com.IServiceProvider;

namespace Dydus.Windows;

/// <summary>
/// Opens web pages and pages of the Microsoft Store through the Windows shell that is already running. WHY: this process runs as administrator, and a
/// browser it started itself would run as administrator too. Explorer runs as the logged-on user, so what it starts does
/// as well (Raymond Chen, "How can I launch an unelevated process from my elevated process").
/// </summary>
public static class ShellLauncher
{
    /// <summary>WHY a limit: the calls go into Explorer, which may hang.</summary>
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(10);

    private const int ShowNormal = 1;

    private const int ProductIdLength = 12;

    /// <summary>Opens <paramref name="page"/> in the user's browser.</summary>
    /// <returns>Null when Explorer took it, else why not.</returns>
    /// <exception cref="ArgumentException">Not a web page. WHY refused: the shell would run whatever else it is given.</exception>
    public static Task<string?> OpenPageAsync(Uri page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return page.IsAbsoluteUri && page.Scheme == Uri.UriSchemeHttps
            ? StartAsync(page.AbsoluteUri)
            : throw new ArgumentException("Only https addresses are opened.", nameof(page));
    }

    /// <summary>Opens the page of one product in the Microsoft Store app. Nothing is installed by that.</summary>
    /// <param name="productId">The product's ID in the Store, 12 letters and digits.</param>
    /// <returns>Null when Explorer took it, else why not. A PC without the Store is not noticed here.</returns>
    /// <exception cref="ArgumentException">Not a product ID.</exception>
    public static Task<string?> OpenStorePageAsync(string productId) => StartAsync(StorePage(productId));

    /// <summary>
    /// The address Microsoft documents for a product's page in the Store app. WHY built here from the ID alone: the Store takes
    /// other commands in the same kind of address, and the shell would run whatever else it is given.
    /// </summary>
    internal static string StorePage(string productId)
    {
        ArgumentNullException.ThrowIfNull(productId);
        return productId.Length == ProductIdLength && productId.All(char.IsAsciiLetterOrDigit)
            ? $"ms-windows-store://pdp/?ProductId={productId}"
            : throw new ArgumentException("Not a product ID of the Microsoft Store.", nameof(productId));
    }

    private static async Task<string?> StartAsync(string address)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Open(address);
                done.SetResult(null);
            }
#pragma warning disable CA1031 // WHY every exception: it is on its own thread, where one would end the app; the caller then copies the address.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                done.SetResult(ex.Message);
            }
        })
        {
            IsBackground = true,
        };

        // WHY: the shell's objects are made for a single-threaded apartment.
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try
        {
            return await done.Task.WaitAsync(_limit).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return "The Windows shell did not answer.";
        }
    }

    private static void Open(string address)
    {
        // The desktop is the one shell window that is always there; its view leads to the Application object in Explorer.
        // Learn (FindWindowSW): S_FALSE and no object when the window is not found, e.g. when no shell runs.
        var windows = (IShellWindows)new ShellWindows();
        object desktop = windows.FindWindowSW((int)PInvoke.CSIDL_DESKTOP, null!, ShellWindowTypeConstants.SWC_DESKTOP, out _, ShellWindowFindWindowOptions.SWFO_NEEDDISPATCH)
            ?? throw new InvalidOperationException("The Windows shell is not running.");
        ((IServiceProvider)desktop).QueryService(PInvoke.SID_STopLevelBrowser, out IShellBrowser browser);
        browser.QueryActiveShellView(out var view);
        var shell = (IShellDispatch2)((IShellFolderViewDual)Background(view)).Application;

        LetShellComeForward();
        var file = (BSTR)Marshal.StringToBSTR(address);
        try
        {
            shell.ShellExecute(file, "", "", "open", ShowNormal);
        }
        finally
        {
            Marshal.FreeBSTR(file);
        }
    }

    /// <summary>
    /// The view's automation object. WHY asked for as IDispatch and only then cast: the view answers E_NOINTERFACE when it is
    /// asked for IShellFolderViewDual itself.
    /// </summary>
    private static unsafe object Background(IShellView view)
    {
        var dispatch = new Guid("00020400-0000-0000-C000-000000000046");
        view.GetItemObject(_SVGIO.SVGIO_BACKGROUND, &dispatch, out void* found);
        try
        {
            return Marshal.GetObjectForIUnknown((nint)found);
        }
        finally
        {
            Marshal.Release((nint)found);
        }
    }

    /// <summary>WHY: otherwise the browser opens behind this window, because the click was made here and not in Explorer.</summary>
    private static unsafe void LetShellComeForward()
    {
        uint process;
        if (PInvoke.GetShellWindow() is { IsNull: false } window && PInvoke.GetWindowThreadProcessId(window, &process) != 0)
        {
            PInvoke.AllowSetForegroundWindow(process);
        }
    }
}
