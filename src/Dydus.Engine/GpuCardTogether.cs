using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>
/// An NVIDIA or AMD card of a run whose driver goes in with another one's: the same release, so one download and one install do
/// both (<see cref="GpuCardInstall.IsAlsoFor"/>). It only has its own row, entry and options.
/// </summary>
internal sealed class GpuCardTogether : ICardInstall
{
    private readonly CardPlan _card;
    private readonly GpuCardInstall _first;
    private readonly HistoryFile _history;
    private readonly IProgress<UpdateEvent>? _progress;

    /// <param name="first">The card whose install this one waits for; its row comes before this one's.</param>
    public GpuCardTogether(CardPlan card, GpuCardInstall first, HistoryFile history, int index, IProgress<UpdateEvent>? progress)
    {
        (_card, _first, _history, _progress) = (card, first, history, progress);
        first.AddTogether(card.Check.Gpu.Device);
        progress?.Report(new DownloadJoined(index));
    }

    public Task Ready => _first.Ready;

    public ICardInstall? GoesInWith => _first;

    public bool WillInstall => false;

    public Task InstallAsync(RestorePointHandle? point, Action<HistoryEntry> record)
    {
        var entry = NotInstalled(_first.ProblemForOthers ?? (_card.Check.Gpu.Vendor == GpuVendor.Nvidia ? "NVIDIA's setup did not change this card's driver" : "Windows did not change this card's driver"), point);
        record(entry);
        if (entry.Result is InstallResult.Installed or InstallResult.RebootRequired)
        {
            GpuOptionRun.ApplySettings(
                _card.Check.Gpu, _card.Options, _card.Check.Offer!.Name, entry.Result == InstallResult.RebootRequired, _history, point, GpuOptionCalls.Windows, _progress, record);
        }

        return Task.CompletedTask;
    }

    /// <remarks>WHY the install's entry first: a run that is stopped now has changed this card already.</remarks>
    public HistoryEntry NotInstalled(string reason, RestorePointHandle? point) =>
        _first.EntryOf(_card.Check.Gpu.Device, point)
        ?? GpuUpdater.Entry(_history, _card.Check.Gpu.Device, _card.Check.Offer!, InstallResult.Failed, reason, point, null, null, null);
}
