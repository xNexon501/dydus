using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Services;

namespace Dydus.Windows;

/// <summary>Gives a service its start type back. Needs an elevated process.</summary>
public static class ServiceConfig
{
    private const int AutoStart = 2;

    /// <summary>
    /// Sets the start type through the service control manager (<c>ChangeServiceConfigW</c>, the documented way; the
    /// registry value is the manager's own store) and starts a service that starts with Windows. True when the service
    /// works only after a restart: it could not be started now.
    /// </summary>
    /// <exception cref="Win32Exception">The service is not there or the change was refused.</exception>
    public static bool SetStart(string name, int startType)
    {
        ArgumentNullException.ThrowIfNull(name);
        using var manager = PInvoke.OpenSCManager(null, null, PInvoke.SC_MANAGER_CONNECT);
        if (manager.IsInvalid)
        {
            throw new Win32Exception();
        }

        using var service = PInvoke.OpenService(manager, name, PInvoke.SERVICE_CHANGE_CONFIG | PInvoke.SERVICE_START);
        if (service.IsInvalid)
        {
            throw new Win32Exception();
        }

        // WHY SERVICE_NO_CHANGE and nulls for the rest: only the start type is ours to change. WHY the raw call: the
        // friendly overload always passes the tag pointer, and a non-null one asks for a new tag.
        bool added = false;
        service.DangerousAddRef(ref added);
        try
        {
            var handle = (SC_HANDLE)service.DangerousGetHandle();
            unsafe
            {
                if (!PInvoke.ChangeServiceConfig(handle, (ENUM_SERVICE_TYPE)PInvoke.SERVICE_NO_CHANGE, (SERVICE_START_TYPE)(uint)startType, (SERVICE_ERROR)PInvoke.SERVICE_NO_CHANGE, default, default, null, default, default, default, default))
                {
                    throw new Win32Exception();
                }

                // WHY only a service that starts with Windows: one started on demand is started by whoever needs it (a
                // driver service by its device).
                if (startType != AutoStart)
                {
                    return false;
                }

                return !PInvoke.StartService(handle, 0, null) && (WIN32_ERROR)Marshal.GetLastPInvokeError() != WIN32_ERROR.ERROR_SERVICE_ALREADY_RUNNING;
            }
        }
        finally
        {
            if (added)
            {
                service.DangerousRelease();
            }
        }
    }
}
