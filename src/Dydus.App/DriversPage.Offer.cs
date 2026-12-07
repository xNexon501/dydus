using Dydus.Core.Background;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>The results screen's one-time offer to turn on the background check.</summary>
public sealed partial class DriversPage
{
    private bool _offerBusy;

    /// <summary>
    /// After a check: shows the offer until it is answered, only when no background check task exists (not when it is
    /// on, on for another account, or Task Scheduler can't be asked).
    /// </summary>
    private async void ShowBackgroundOffer()
    {
        if (OfferBar.IsOpen || _offerBusy || AppConfig.Settings.BackgroundOfferAnswered)
        {
            return;
        }

        BackgroundStatus? status;
        try
        {
            // WHY Task.Run: Task Scheduler is asked through COM, which may take a moment.
            status = await Task.Run(BackgroundSchedule.Read);
        }
        catch (Exception ex) when (BackgroundCopy.IsError(ex))
        {
            return;
        }

        if (status is null && !AppConfig.Settings.BackgroundOfferAnswered && !OfferBar.IsOpen)
        {
            OfferBar.Severity = InfoBarSeverity.Informational;
            OfferBar.Message = Strings.Get("Results_BackgroundOffer");
            OfferButtons.Visibility = Visibility.Visible;
            OfferBar.IsOpen = true;
        }
    }

    private async void OnOfferTurnOnClick(object sender, RoutedEventArgs e)
    {
        if (_offerBusy)
        {
            return;
        }

        _offerBusy = true;
        OfferButtons.IsHitTestVisible = false;
        OfferBar.IsClosable = false;
        string? error = null;
        bool alreadyThere = false;
        await BackgroundCopy.Gate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                try
                {
                    // WHY read first: the check may have been turned on (another frequency) or set up by another
                    // account since the bar was shown; "Turn on" must not change that.
                    if (BackgroundSchedule.Read() is not null)
                    {
                        alreadyThere = true;
                        return;
                    }

                    BackgroundSchedule.TurnOn(CheckFrequency.Weekly, () => AppConfig.Settings);
                }
                catch (Exception ex) when (BackgroundCopy.IsError(ex))
                {
                    error = ex.Message;
                }
            });
        }
        finally
        {
            BackgroundCopy.Gate.Release();
            _offerBusy = false;
            OfferButtons.IsHitTestVisible = true;
            OfferBar.IsClosable = true;
        }

        if (error is not null)
        {
            // The buttons stay: the user can try again or say no.
            OfferBar.Severity = InfoBarSeverity.Error;
            OfferBar.Message = Strings.Format("Error_Background", error);
            OfferBar.IsOpen = true;
            return;
        }

        if (alreadyThere)
        {
            // Settings shows what it is; nothing to offer any more.
            BackgroundCopy.OfferAnswered();
            OfferBar.IsOpen = false;
            return;
        }

        // WHY the buttons go first: saving the answer raises AppConfig.Changed at once, and CloseAnsweredOffer closes
        // a bar that still shows its buttons, so the success message would never be seen.
        OfferBar.Severity = InfoBarSeverity.Success;
        OfferBar.Message = Strings.Get("Results_BackgroundOn");
        OfferButtons.Visibility = Visibility.Collapsed;
        BackgroundCopy.OfferAnswered();
    }

    /// <summary>After a settings change: the offer closes once it was answered elsewhere (the switch in Settings).</summary>
    private void CloseAnsweredOffer()
    {
        if (OfferBar.IsOpen && !_offerBusy && OfferButtons.Visibility == Visibility.Visible && AppConfig.Settings.BackgroundOfferAnswered)
        {
            OfferBar.IsOpen = false;
        }
    }

    private void OnOfferNoThanksClick(object sender, RoutedEventArgs e)
    {
        if (!_offerBusy)
        {
            BackgroundCopy.OfferAnswered();
            OfferBar.IsOpen = false;
        }
    }

    private void OnOfferCloseClick(InfoBar sender, object args)
    {
        if (!_offerBusy && OfferButtons.Visibility == Visibility.Visible)
        {
            BackgroundCopy.OfferAnswered();
        }
    }
}
