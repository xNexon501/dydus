using Dydus.Core;
using Dydus.Windows;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>Content dialogs and their text, the same on every page.</summary>
internal static class Dialogs
{
    private static int _open;

    /// <summary>
    /// Whether a dialog shown through <see cref="ShowAsync"/> is open. WHY: only one ContentDialog can be open at a
    /// time; ShowAsync throws for a second one.
    /// </summary>
    public static bool AnyOpen => _open > 0;

    /// <summary>
    /// Shows <paramref name="dialog"/>, counted in <see cref="AnyOpen"/> from before it opens until it closed. While
    /// another one is open it is not shown and counts as cancelled (<see cref="ContentDialogResult.None"/>). WHY: the
    /// click handlers are async void, so the exception of a second dialog would end the app; an assistive tool can
    /// press a button behind an open dialog. A question that must not get lost waits with
    /// <see cref="WaitUntilNoneOpenAsync"/> first.
    /// </summary>
    public static async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        if (AnyOpen)
        {
            return ContentDialogResult.None;
        }

        _open++;
        try
        {
            return await dialog.ShowAsync();
        }
        finally
        {
            _open--;
        }
    }

    /// <summary>Waits (on the UI thread) until no dialog is open, so the next one can be shown.</summary>
    public static async Task WaitUntilNoneOpenAsync()
    {
        while (_open > 0)
        {
            await Task.Delay(200);
        }
    }

    public static ContentDialog Create(XamlRoot root, string title, object content, string? primary, string? secondary, string close)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"],
            Title = title,
            Content = content,
            CloseButtonText = close,
        };

        if (primary is not null)
        {
            dialog.PrimaryButtonText = primary;
        }

        if (secondary is not null)
        {
            dialog.SecondaryButtonText = secondary;
        }

        return dialog;
    }

    /// <summary>
    /// For the question before a download or install: on battery a warning at the top; at
    /// <see cref="BatteryRule.MinPercent"/> % or less it says to plug in the charger and the primary button is off.
    /// </summary>
    public static void AddBattery(ContentDialog dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        var (advice, percent) = PowerInfo.Battery();
        if (advice == BatteryAdvice.None || dialog.Content is not Panel panel)
        {
            return;
        }

        bool low = advice == BatteryAdvice.TooLow;
        panel.Children.Insert(0, new InfoBar
        {
            Severity = low ? InfoBarSeverity.Error : InfoBarSeverity.Warning,
            IsOpen = true,
            IsClosable = false,
            Message = low ? Strings.Format("Battery_TooLow", percent ?? 0) : Strings.Get("Battery_PlugIn"),
        });
        dialog.IsPrimaryButtonEnabled = !low;
    }

    public static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
}
