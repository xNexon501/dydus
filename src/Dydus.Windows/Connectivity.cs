using System.Runtime.InteropServices;
using Windows.Win32.Networking.NetworkListManager;

namespace Dydus.Windows;

/// <summary>Whether Windows sees a connection to the internet (Network List Manager).</summary>
public static class Connectivity
{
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
