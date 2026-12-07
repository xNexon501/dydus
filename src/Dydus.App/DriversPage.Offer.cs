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
        string? error = null;
        await BackgroundCopy.Gate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                try
                {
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
        }

        if (error is not null)
        {
            // The buttons stay: the user can try again or say no.
            OfferBar.Severity = InfoBarSeverity.Error;
            OfferBar.Message = Strings.Format("Error_Background", error);
            return;
        }

        BackgroundCopy.OfferAnswered();
        OfferBar.Severity = InfoBarSeverity.Success;
        OfferBar.Message = Strings.Get("Results_BackgroundOn");
        OfferButtons.Visibility = Visibility.Collapsed;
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
