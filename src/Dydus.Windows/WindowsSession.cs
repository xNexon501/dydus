using System.Security;
using Microsoft.Win32;

namespace Dydus.Windows;

/// <summary>
/// A mark that lives exactly as long as Windows runs, to tell whether it was restarted since. WHY not the clock: when it
/// is set back, a time from before the restart looks newer than the restart, and "restart needed" never goes away.
/// WHY a volatile registry key: Windows documents that one under HKEY_LOCAL_MACHINE is lost only by a full shutdown, so
/// a shutdown with fast startup keeps it, and that one does not finish a driver install either.
/// </summary>
public static class WindowsSession
{
    private const string Key = @"SOFTWARE\Dydus";
    private const string Value = "Session";

    /// <summary>The mark of the running Windows, or null when none was made since it was started (or it can't be read).</summary>
    public static string? Read()
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(Key);
            return key?.GetValue(Value) as string;
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The mark of the running Windows, made now when there is none. Null when it can't be made (needs administrator rights).</summary>
    public static string? Mark()
    {
        if (Read() is { } mark)
        {
            return mark;
        }

        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.CreateSubKey(Key, RegistryKeyPermissionCheck.ReadWriteSubTree, RegistryOptions.Volatile);
            mark = Guid.NewGuid().ToString("N");
            key.SetValue(Value, mark, RegistryValueKind.String);
            return mark;
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
