using System.Runtime.InteropServices;
using Windows.Win32.Networking.NetworkListManager;

namespace Dydus.Windows;

/// <summary>Whether Windows sees a connection to the internet (Network List Manager).</summary>
public static class Connectivity
{
    /// <summary>Waits until Windows sees the internet, at most <paramref name="limit"/> (after a logon or a network driver's install).</summary>
    public static async Task WaitForInternetAsync(TimeSpan limit, CancellationToken ct)
    {
        long until = Environment.TickCount64 + (long)limit.TotalMilliseconds;
        while (!MayHaveInternet() && Environment.TickCount64 < until)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// False only when Windows says there is no internet. WHY true when it can't be asked: the caller then goes by what
    /// the sources answered.
    /// </summary>
    public static bool MayHaveInternet()
    {
        try
        {
            return ((INetworkListManager)new NetworkListManager()).IsConnectedToInternet;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return true;
        }
    }
}
