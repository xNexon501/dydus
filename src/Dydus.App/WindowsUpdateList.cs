using Dydus.Engine;
using Dydus.Sources;
using Dydus.Sources.WindowsUpdate;

namespace Dydus.App;

/// <summary>
/// What Windows Update has for the devices of the last scan, and the mark that hides it there. WHY in one place: the
/// Drivers tab and the Graphics card tab show the same mark. Used on the UI thread only.
/// </summary>
internal static class WindowsUpdateList
{
    private static readonly Dictionary<string, IReadOnlyList<WindowsUpdateDriver>> _drivers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Raised when the list, or a mark in it, changed.</summary>
    public static event EventHandler? Changed;

    /// <summary>What Windows Update has for a device; empty when nothing, or when it was not asked.</summary>
    public static IReadOnlyList<WindowsUpdateDriver> Of(string deviceInstanceId) => _drivers.GetValueOrDefault(deviceInstanceId, []);

    /// <summary>All of it is hidden, so Windows Update leaves the device alone.</summary>
    public static bool IsHidden(string deviceInstanceId) => Of(deviceInstanceId) is { Count: > 0 } list && list.All(d => d.IsHidden);

    /// <summary>The button's text; empty when Windows Update has nothing for the device.</summary>
    public static string ButtonText(string deviceInstanceId) =>
        Of(deviceInstanceId).Count == 0 ? "" : Strings.Get(IsHidden(deviceInstanceId) ? "Row_ShowInWindowsUpdate" : "Row_HideInWindowsUpdate");

    /// <summary>What the button is about, as Windows Update names it.</summary>
    public static string ButtonTip(string deviceInstanceId) =>
        Strings.Format("Row_WindowsUpdateHas", string.Join(", ", Of(deviceInstanceId).Select(d => d.Title).Distinct()));

    /// <summary>After a scan.</summary>
    public static void Show(CheckRun run)
    {
        _drivers.Clear();
        foreach (var (device, drivers) in run.WindowsUpdateDrivers)
        {
            _drivers[device] = drivers;
        }

        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>Hides what Windows Update has for the device, or shows it there again when all of it is hidden.</summary>
    /// <returns>Null when it is done, else what to tell the user.</returns>
    public static async Task<string?> ToggleAsync(string deviceInstanceId)
    {
        bool hide = !IsHidden(deviceInstanceId);
        List<string> ids = [.. Of(deviceInstanceId).Where(d => d.IsHidden != hide).Select(d => d.UpdateId).Distinct(StringComparer.OrdinalIgnoreCase)];
        if (ids.Count == 0)
        {
            return null;
        }

        IReadOnlyList<string> done;
        try
        {
            done = await EngineCalls.Current.HideInWindowsUpdate(ids, hide);
        }
        catch (SourceException ex)
        {
            return Strings.Format("Error_HideInWindowsUpdate", ex.Message);
        }

        // WHY for every device: one update can be for several of them, and the mark is on the update.
        foreach (string device in _drivers.Keys.ToList())
        {
            _drivers[device] = [.. _drivers[device].Select(d => done.Contains(d.UpdateId, StringComparer.OrdinalIgnoreCase) ? d with { IsHidden = hide } : d)];
        }

        Changed?.Invoke(null, EventArgs.Empty);
        return done.Count < ids.Count ? Strings.Get("Error_NotInWindowsUpdate") : null;
    }
}
