using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace Dydus.App;

/// <summary>
/// A list whose choice is applied at once (language, driver version): closed, it leaves the keys and the mouse wheel that
/// scroll a page alone. WHY: a click on an empty spot of the page can put the focus on a control, and an arrow key meant
/// for scrolling then changed the language.
/// </summary>
public sealed partial class SteadyComboBox : ComboBox
{
    protected override void OnPreviewKeyDown(KeyRoutedEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (!IsDropDownOpen
            && e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown
            && !InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down))
        {
            e.Handled = true;
        }
    }

    protected override void OnPointerWheelChanged(PointerRoutedEventArgs e)
    {
        // WHY nothing when closed: ComboBox itself changes the choice of a focused closed list; unhandled, the wheel
        // goes on to the page's scroll area.
        if (IsDropDownOpen)
        {
            base.OnPointerWheelChanged(e);
        }
    }
}
