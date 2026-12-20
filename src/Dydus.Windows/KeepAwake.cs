using global::Windows.Win32;
using global::Windows.Win32.System.Power;
using global::Windows.Win32.System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Dydus.Windows;

/// <summary>
/// Keeps Windows from going to sleep while a run downloads or installs; the display may still turn off. WHY a power
/// request and not <c>SetThreadExecutionState</c>: that one belongs to the thread that called it, and a run continues
/// on other threads after each await. Microsoft Learn ("PowerSetRequest"): <c>PowerRequestSystemRequired</c> keeps the
/// system running instead of sleeping after a period of inactivity; a sleep the user starts (power button, lid) still
/// wins. <c>powercfg /requests</c> shows the reason text.
/// </summary>
public sealed class KeepAwake : IDisposable
{
    private readonly SafeFileHandle _request;
    private bool _disposed;

    private KeepAwake(SafeFileHandle request) => _request = request;

    /// <summary>The request, or null when Windows refused it. WHY never an error: a PC that may sleep is no reason to stop a run.</summary>
    public static unsafe KeepAwake? Start(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        fixed (char* text = reason)
        {
            var context = new REASON_CONTEXT
            {
                Version = PInvoke.POWER_REQUEST_CONTEXT_VERSION,
                Flags = POWER_REQUEST_CONTEXT_FLAGS.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
            };
            context.Reason.SimpleReasonString = text;
            var request = PInvoke.PowerCreateRequest(context);
            if (request.IsInvalid)
            {
                request.Dispose();
                return null;
            }

            if (!PInvoke.PowerSetRequest(request, POWER_REQUEST_TYPE.PowerRequestSystemRequired))
            {
                request.Dispose();
                return null;
            }

            return new KeepAwake(request);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        PInvoke.PowerClearRequest(_request, POWER_REQUEST_TYPE.PowerRequestSystemRequired);
        _request.Dispose();
    }
}
