using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>Moves the keyboard focus when a page changes its screen by itself (a scan ended, a run ended).</summary>
internal static class ScreenFocus
{
    /// <param name="page">The page that changed. Nothing happens while it is hidden: the user is on another tab.</param>
    /// <param name="control">Where the focus goes, when it can take it.</param>
    public static void Move(Page page, Control control) =>
        // WHY deferred: the new screen was only just made visible, and a control without a layout can't take the focus.
        page.DispatcherQueue.TryEnqueue(() =>
        {
            if (page.Visibility == Visibility.Visible && !Dialogs.AnyOpen)
            {
                control.Focus(FocusState.Programmatic);
            }
        });
}

/// <summary>Small functions for x:Bind.</summary>
internal static class ScreenText
{
    /// <summary>An empty line takes no room.</summary>
    public static Visibility WhenAny(string? text) => string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
}
