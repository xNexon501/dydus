using System.Security;
using Microsoft.Win32;

namespace Dydus.Windows;

/// <summary>
/// Windows' own setting that keeps drivers out of Windows Update (Microsoft Learn, "Exclude drivers from quality updates",
/// the policy "Do not include drivers with Windows Updates"). WHY nothing of ours is saved: Windows' value is the truth, also
/// when somebody else set it.
/// WHY no promise anywhere that Windows never changes a driver again: Learn says that drivers which come with Windows are part of its
/// security updates and are not covered.
/// </summary>
public static class WindowsUpdatePolicy
{
    private const string Key = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string Value = "ExcludeWUDriversInQualityUpdate";

    /// <summary>
    /// Whether Microsoft names this edition for the policy (Learn, "Policy CSP - Update": Pro and up). WHY not refused on Home:
    /// people report both, that it works there and that it does nothing, so the user is told.
    /// </summary>
    public static bool IsSupported() => SystemInfoReader.Read().OsEdition?.StartsWith("Core", StringComparison.OrdinalIgnoreCase) != true;

    /// <summary>Whether Windows Update leaves drivers out; null when that can't be read.</summary>
    public static bool? KeepsDriversOut()
    {
        try
        {
            // WHY the 64-bit view by name: a 32-bit process would read another key.
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(Key);
            return key?.GetValue(Value) is 1;
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Keeps drivers out of Windows Update, or lets them in again. Needs an elevated process. WHY deleted and not 0: without
    /// the value the policy is "not configured", as on a fresh Windows.
    /// </summary>
    /// <returns>Null when it is done, else why not.</returns>
    public static string? KeepDriversOut(bool keepOut)
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            if (keepOut)
            {
                using var key = machine.CreateSubKey(Key);
                key.SetValue(Value, 1, RegistryValueKind.DWord);
            }
            else
            {
                using var key = machine.OpenSubKey(Key, writable: true);
                key?.DeleteValue(Value, throwOnMissingValue: false);
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or SecurityException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }
}
