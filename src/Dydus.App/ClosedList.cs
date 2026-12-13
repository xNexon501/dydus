using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace Dydus.App;

/// <summary>Lists whose choice is applied at once (language, driver version).</summary>
internal static class ClosedList
{
    /// <summary>
    /// Keeps the keys that scroll a page from changing a closed list. WHY: the click on an empty spot of the page can
    /// put the focus on a control, and an arrow key meant for scrolling then changed the language.
    /// </summary>
    public static void KeepKey(object sender, KeyRoutedEventArgs e)
    {
        if (sender is ComboBox { IsDropDownOpen: false }
            && e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown
            && !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down))
        {
            e.Handled = true;
        }
    }
}
