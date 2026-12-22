using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Dydus.Core;
using Windows.Win32;
using Windows.Win32.Security;
using Windows.Win32.System.Threading;

namespace Dydus.Windows;

/// <summary>
/// Runs file work as the logged-on user (the Windows shell's token) instead of with this process's admin token.
/// WHY: an elevated process writing into a folder the user owns (<c>%LOCALAPPDATA%</c>) follows any link the user, or
/// malware running as the user, put there, e.g. a junction to <c>System32</c>. Done with the user's own token, Windows
/// checks the write against the user's rights, so such a link gains nothing.
/// </summary>
public static class ShellUser
{
    /// <summary>
    /// Runs <paramref name="work"/> on this thread impersonating the shell's user, or directly when this process is not
    /// elevated (it then has the user's rights already).
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">
    /// No shell runs, it belongs to another account (e.g. the app was started with "Run as different user"), or its
    /// token could not be used. Nothing was run then.
    /// </exception>
    public static void Run(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        using var self = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(self).IsInRole(WindowsBuiltInRole.Administrator))
        {
            work();
            return;
        }

        using var shell = OpenShellIdentity();

        // WHY the same account only: the files are this account's own profile (that is where the paths point); acting
        // as another user would write into this profile with someone else's rights.
        if (shell.User is null || shell.User != self.User)
        {
            throw new UnauthorizedAccessException(
                $"The Windows shell runs as another user than {ProductInfo.Name} ({shell.Name}). Start {ProductInfo.Name} from the account you are logged on with.");
        }

        bool started = false;
        try
        {
            WindowsIdentity.RunImpersonated(shell.AccessToken, () =>
            {
                // Learn (ImpersonateLoggedOnUser): a token below SecurityImpersonation "cannot be used for
                // impersonation". File access would then fail anyway; checked so the reason is clear.
                using var thread = WindowsIdentity.GetCurrent(ifImpersonating: true);
                if (thread?.ImpersonationLevel is not (TokenImpersonationLevel.Impersonation or TokenImpersonationLevel.Delegation))
                {
                    throw new UnauthorizedAccessException($"Could not act as the logged-on user (impersonation level {thread?.ImpersonationLevel}).");
                }

                started = true;
                work();
            });
        }
        catch (SecurityException ex) when (!started)
        {
            // RunImpersonated reports a failed ImpersonateLoggedOnUser as SecurityException; callers handle the
            // documented UnauthorizedAccessException (e.g. a cache that is then skipped).
            throw new UnauthorizedAccessException($"Could not act as the logged-on user: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Like <see cref="Run"/>, for a file the person at the keyboard picked (a save dialog, a path on the command line).
    /// When the shell's user can't be acted as, <paramref name="work"/> runs with this process's own rights instead.
    /// WHY the fallback here and not in <see cref="Run"/>: a standard user who starts DYDUŚ with an administrator's
    /// password has a shell of another account, and could otherwise never save a report. That administrator picked
    /// the path in their own session, so it is their choice where the file goes, as with any program they run.
    /// </summary>
    public static void RunForChosenFile(Action work)
    {
        ArgumentNullException.ThrowIfNull(work);
        bool started = false;
        try
        {
            Run(() =>
            {
                started = true;
                work();
            });
        }
        catch (UnauthorizedAccessException) when (!started)
        {
            work();
        }
    }

    /// <inheritdoc cref="RunForChosenFile(Action)"/>
    public static T RunForChosenFile<T>(Func<T> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        T result = default!;

        // WHY a block body: "() => result = work()" is an expression of type T, so it would bind to this overload
        // again and recurse until the stack overflows.
        RunForChosenFile(() =>
        {
            result = work();
        });
        return result;
    }

    /// <summary>The SID of the user of the shell on this desktop: who is logged on, whatever account this process runs as.</summary>
    /// <exception cref="UnauthorizedAccessException">There is no shell, or its token could not be read.</exception>
    public static string Sid()
    {
        using var shell = OpenShellIdentity();
        return shell.User?.Value ?? throw new UnauthorizedAccessException("The Windows shell's account has no SID.");
    }

    /// <summary>The user of the shell (<c>explorer.exe</c>) on this desktop, with its token.</summary>
    private static WindowsIdentity OpenShellIdentity()
    {
        // Learn (GetShellWindow): "If no Shell process is present, the return value is NULL."
        var window = PInvoke.GetShellWindow();
        if (window.IsNull)
        {
            throw new UnauthorizedAccessException("The Windows shell is not running, so the logged-on user's files can't be written safely.");
        }

        uint processId;
        unsafe
        {
            if (PInvoke.GetWindowThreadProcessId(window, &processId) == 0 || processId == 0)
            {
                throw new UnauthorizedAccessException($"Could not find the Windows shell's process (error {Marshal.GetLastPInvokeError()}).");
            }
        }

        // Learn (OpenProcessToken): the process handle needs PROCESS_QUERY_LIMITED_INFORMATION. The token needs
        // TOKEN_QUERY and TOKEN_DUPLICATE: WindowsIdentity duplicates it, and impersonating a primary token needs both.
        using var process = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (process.IsInvalid)
        {
            throw new UnauthorizedAccessException($"Could not open the Windows shell's process (error {Marshal.GetLastPInvokeError()}).");
        }

        if (!PInvoke.OpenProcessToken(process, TOKEN_ACCESS_MASK.TOKEN_QUERY | TOKEN_ACCESS_MASK.TOKEN_DUPLICATE, out var token))
        {
            throw new UnauthorizedAccessException($"Could not open the Windows shell's token (error {Marshal.GetLastPInvokeError()}).");
        }

        using (token)
        {
            try
            {
                // WindowsIdentity keeps its own duplicate of the handle, so ours can be closed.
                return new WindowsIdentity(token.DangerousGetHandle());
            }
            catch (Exception ex) when (ex is SecurityException or ArgumentException)
            {
                throw new UnauthorizedAccessException($"Could not use the Windows shell's token: {ex.Message}", ex);
            }
        }
    }
}
