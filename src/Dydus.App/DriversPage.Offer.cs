using Dydus.Core.Background;
using Dydus.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Dydus.App;

/// <summary>
/// The results screen's one-time offer to turn on the background check; in the portable app, which has none, the offer
/// to install DYDUŚ.
/// </summary>
public sealed partial class DriversPage
{
    private bool _offerBusy;

    /// <summary>This form's offer was answered: the install offer in the portable app, the background check one otherwise.</summary>
    private static bool OfferWasAnswered =>
        PortableInstall.IsPortable ? AppConfig.Settings.InstallOfferAnswered : AppConfig.Settings.BackgroundOfferAnswered;

    private static void AnswerOffer()
    {
        if (PortableInstall.IsPortable)
        {
            PortableInstall.OfferAnswered();
        }
        else
        {
            BackgroundCopy.OfferAnswered();
        }
    }

    /// <summary>
    /// After a check: shows the offer until it is answered, only when no background check task exists (not when it is
    /// on, on for another account, or Task Scheduler can't be asked). In the portable app a task means DYDUŚ is
    /// installed too, so the install offer is left out as well.
    /// </summary>
    private async void ShowBackgroundOffer()
    {
        if (OfferBar.IsOpen || _offerBusy || OfferWasAnswered)
        {
            return;
        }

        BackgroundStatus? status;
        try
        {
            // WHY Task.Run: Task Scheduler is asked through COM, which may take a moment.
            status = await Task.Run(EngineCalls.Current.ReadBackground);
        }
        catch (Exception ex) when (BackgroundCopy.IsError(ex))
        {
            return;
        }

        if (status is null && !OfferWasAnswered && !OfferBar.IsOpen)
        {
            OfferBar.Severity = InfoBarSeverity.Informational;
            OfferBar.Message = Strings.Get(PortableInstall.IsPortable ? "Portable_Note" : "Results_BackgroundOffer");
            OfferTurnOnButton.Visibility = PortableInstall.IsPortable ? Visibility.Collapsed : Visibility.Visible;
            OfferInstallButton.Visibility = PortableInstall.IsPortable ? Visibility.Visible : Visibility.Collapsed;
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
        Exception? error = null;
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
                    if (EngineCalls.Current.ReadBackground() is not null)
                    {
                        alreadyThere = true;
                        return;
                    }

                    EngineCalls.Current.TurnOnBackground(CheckFrequency.Weekly, () => AppConfig.Settings);
                }
                catch (Exception ex) when (BackgroundCopy.IsError(ex))
                {
                    error = ex;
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
            OfferBar.Message = Fault.Of("Error_Background", error).Short;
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

    /// <summary>
    /// "Install" (portable app). WHY the offer stays unanswered: after the install, the installed DYDUŚ shows its own
    /// offer to turn the background check on, the reason the user installed it. On an error the bar shows it and keeps
    /// its buttons.
    /// </summary>
    private async void OnOfferInstallClick(object sender, RoutedEventArgs e)
    {
        if (_offerBusy)
        {
            return;
        }

        _offerBusy = true;
        OfferButtons.IsHitTestVisible = false;
        OfferBar.IsClosable = false;
        Fault? error;
        try
        {
            error = await PortableInstall.RunAsync(XamlRoot, text =>
            {
                OfferBar.Severity = InfoBarSeverity.Informational;
                OfferBar.Message = text;
            });
        }
        finally
        {
            _offerBusy = false;
            OfferButtons.IsHitTestVisible = true;
            OfferBar.IsClosable = true;
        }

        OfferBar.Severity = error is null ? InfoBarSeverity.Informational : InfoBarSeverity.Error;
        OfferBar.Message = error?.Short ?? Strings.Get("Portable_Note");
    }

    /// <summary>After a settings change: the offer closes once it was answered elsewhere (the switch in Settings).</summary>
    private void CloseAnsweredOffer()
    {
        if (OfferBar.IsOpen && !_offerBusy && OfferButtons.Visibility == Visibility.Visible && OfferWasAnswered)
        {
            OfferBar.IsOpen = false;
        }
    }

    private void OnOfferNoThanksClick(object sender, RoutedEventArgs e)
    {
        if (!_offerBusy)
        {
            AnswerOffer();
            OfferBar.IsOpen = false;
        }
    }

    private void OnOfferCloseClick(InfoBar sender, object args)
    {
        if (!_offerBusy && OfferButtons.Visibility == Visibility.Visible)
        {
            AnswerOffer();
        }
    }
}
