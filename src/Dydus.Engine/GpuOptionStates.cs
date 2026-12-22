using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Settings;

namespace Dydus.Engine;

/// <summary>
/// What Windows has now for each option of a card, whoever changed it: the ticks show this. WHY read and not taken from the
/// history: another program (or the user) may have changed the same value, and the tick must not claim what is not there.
/// Only the places the options own are read, plus the second ways other tools are known to use (MPO's
/// <c>DisableOverlays</c>, a disabled AMD service). A way nobody documented is not seen.
/// </summary>
public static class GpuOptionStates
{
    /// <summary>
    /// WinUtil's "fully disabled" MPO. DYDUŚ never writes it (games flicker and crash with it, WinUtil issue 4896); it is
    /// only read, so that the MPO tick does not say "on" while MPO is off.
    /// </summary>
    private static readonly GpuSetting _disableOverlays = new(
        GpuOption.OverlaysOff,
        GpuSettingPlace.Machine,
        @"SOFTWARE\Microsoft\Windows\Dwm",
        [new("DisableOverlays", false, 1)]);

    private const int ServiceDisabled = 4;

    /// <summary>
    /// The state of each option of the card's vendor, in the order they are shown. AMD's report window is in it only when it is
    /// there or DYDUŚ took it away: a PC that never had it has nothing to disable.
    /// </summary>
    /// <exception cref="System.ComponentModel.Win32Exception">The devices could not be read.</exception>
    public static IReadOnlyList<GpuOptionStatus> Read(GpuDevice card, InstallHistory history) => Read(card, history, GpuOptionCalls.Windows);

    internal static IReadOnlyList<GpuOptionStatus> Read(GpuDevice card, InstallHistory history, GpuOptionCalls calls) => Read(card, history, calls, calls.Scan());

    /// <param name="scan">The present devices, read once by the caller.</param>
    internal static IReadOnlyList<GpuOptionStatus> Read(GpuDevice card, InstallHistory history, GpuOptionCalls calls, IReadOnlyList<Device> scan)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(history);
        var now = scan.FirstOrDefault(d => GpuOptionRun.Same(d.InstanceId, card.Device.InstanceId)) ?? card.Device;
        var states = new List<GpuOptionStatus>();
        foreach (var option in GpuOptions.For(card.Vendor))
        {
            if (option == GpuOption.PhysX)
            {
                states.Add(OfPhysX(calls));
            }
            else if (option == GpuOption.AmdSoftware)
            {
                states.Add(OfAmdSoftware(now, history, calls));
            }
            else if (option == GpuOption.BugReportToolOff)
            {
                if (calls.HasBugReportTool?.Invoke() == true)
                {
                    states.Add(new GpuOptionStatus(option, GpuOptionState.Off, ByDydus: false));
                }
                else if (GpuOptionRun.LastChange(history, option, now.InstanceId) is not null)
                {
                    states.Add(new GpuOptionStatus(option, GpuOptionState.On, ByDydus: true));
                }
            }
            else if (AmdPart.Of(option) is { } part)
            {
                states.Add(OfPart(part, now, history, calls));
            }
            else if (GpuSetting.Of(option) is { } setting)
            {
                states.Add(OfSetting(setting, card, now, scan, history, calls));
            }
        }

        return states;
    }

    /// <summary>
    /// The settings with what Windows has as the choice, so that the next driver goes in with what the PC has now. The same object
    /// when nothing differs. A state that can't be read keeps the choice, and so do two cards of one maker that differ:
    /// they share one tick, and either answer would change the other card. AMD Software from AMD's own setup is no choice: no
    /// install touches it, so no question may list it.
    /// </summary>
    public static AppSettings AsChoice(AppSettings settings, IReadOnlyList<(GpuVendor Vendor, IReadOnlyList<GpuOptionStatus> States)> cards)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(cards);
        var next = settings;
        foreach (var option in cards.SelectMany(c => c.States.Select(s => (c.Vendor, s.Option, s.State, s.Note))).GroupBy(s => (s.Vendor, s.Option)))
        {
            var ticks = option.Select(s => s.State switch
            {
                GpuOptionState.On => s.Note != GpuOptionStateNote.MakersSetup,
                GpuOptionState.Unknown => (bool?)null,
                _ => false,
            }).Distinct().ToList();
            if (ticks is [{ } tick] && next.OptionsFor(option.Key.Vendor).Contains(option.Key.Option) != tick)
            {
                next = next.WithOption(option.Key.Vendor, option.Key.Option, tick);
            }
        }

        return next;
    }

    private static GpuOptionStatus OfPhysX(GpuOptionCalls calls)
    {
        try
        {
            return calls.HasPhysX?.Invoke() == true
                ? new GpuOptionStatus(GpuOption.PhysX, GpuOptionState.On, ByDydus: false, GpuOptionStateNote.Installed)
                : new GpuOptionStatus(GpuOption.PhysX, GpuOptionState.Off, ByDydus: false);
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex))
        {
            return new GpuOptionStatus(GpuOption.PhysX, GpuOptionState.Unknown, ByDydus: false, GpuOptionStateNote.CannotRead);
        }
    }

    private static GpuOptionStatus OfAmdSoftware(Device card, InstallHistory history, GpuOptionCalls calls)
    {
        const GpuOption option = GpuOption.AmdSoftware;
        try
        {
            return calls.AppState?.Invoke() switch
            {
                AmdAppState.Alone => new GpuOptionStatus(option, GpuOptionState.On, GpuOptionRun.LastChange(history, option, card.InstanceId) is not null, GpuOptionStateNote.Installed),
                AmdAppState.MakersSetup => new GpuOptionStatus(option, GpuOptionState.On, ByDydus: false, GpuOptionStateNote.MakersSetup),
                _ => new GpuOptionStatus(option, GpuOptionState.Off, ByDydus: false),
            };
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex))
        {
            return new GpuOptionStatus(option, GpuOptionState.Unknown, ByDydus: false, GpuOptionStateNote.CannotRead);
        }
    }

    private static GpuOptionStatus OfPart(AmdPart part, Device card, InstallHistory history, GpuOptionCalls calls)
    {
        bool byDydus = GpuOptionRun.LastChange(history, part.Option, card.InstanceId) is not null;
        try
        {
            if (calls.FindPart(part) is null)
            {
                return new GpuOptionStatus(part.Option, GpuOptionState.On, byDydus);
            }

            // WHY counted as disabled: the part is installed but can't run, which is what the option is for. Unticking
            // then has to give the service its start type back.
            return part.Service is { } service && calls.ServiceStart?.Invoke(service) == ServiceDisabled
                ? new GpuOptionStatus(part.Option, GpuOptionState.On, ByDydus: false, GpuOptionStateNote.ServiceDisabled)
                : new GpuOptionStatus(part.Option, GpuOptionState.Off, ByDydus: false);
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex))
        {
            return new GpuOptionStatus(part.Option, GpuOptionState.Unknown, byDydus, GpuOptionStateNote.CannotRead);
        }
    }

    private static GpuOptionStatus OfSetting(GpuSetting setting, GpuDevice card, Device now, IReadOnlyList<Device> scan, InstallHistory history, GpuOptionCalls calls)
    {
        var devices = GpuOptionRun.DevicesOf(setting, card, now, scan);
        if (devices.Count == 0)
        {
            return new GpuOptionStatus(setting.Option, GpuOptionState.Unknown, ByDydus: false, GpuOptionStateNote.NoAudioDevice);
        }

        var each = new List<GpuOptionState>();
        bool byDydus = false;
        try
        {
            foreach (var device in devices)
            {
                var read = setting.Values.Select(v => (Value: v, Data: calls.Read(setting, v, device))).ToList();
                each.Add(Classify(setting, read));
                byDydus |= GpuOptionRun.LastChange(history, setting.Option, device.InstanceId) is { } own
                    && GpuOptionRun.Own(setting, own).Any(c => read.Any(r => r.Value.Name == c.Name && r.Data == c.New));
            }

            var state = each.Distinct().Count() == 1 ? each[0] : GpuOptionState.Other;
            if (setting.Option == GpuOption.OverlaysOff && state == GpuOptionState.Off
                && calls.Read(_disableOverlays, _disableOverlays.Values[0], now) == _disableOverlays.Values[0].Value)
            {
                return new GpuOptionStatus(setting.Option, GpuOptionState.Other, ByDydus: false, GpuOptionStateNote.OverlaysDisabledOtherWay);
            }

            return new GpuOptionStatus(setting.Option, state, byDydus && state == GpuOptionState.On, state == GpuOptionState.Other ? GpuOptionStateNote.OtherValue : GpuOptionStateNote.None);
        }
        catch (Exception ex) when (GpuOptionRun.IsExpected(ex))
        {
            return new GpuOptionStatus(setting.Option, GpuOptionState.Unknown, ByDydus: false, GpuOptionStateNote.CannotRead);
        }
    }

    /// <summary>
    /// On when every value is the option's; Off when every value is the maker's: no value, for HDMI audio sleep any idle
    /// time but 0 (the INF's own), for Ansel 1 (on); anything else is Other.
    /// </summary>
    internal static GpuOptionState Classify(GpuSetting setting, IReadOnlyList<(GpuSettingValue Value, uint? Data)> read)
    {
        if (read.All(r => r.Data == r.Value.Value))
        {
            return GpuOptionState.On;
        }

        bool MakersOwn(uint? data) => data is null
            || (setting.Place == GpuSettingPlace.AudioDriver && data != 0)
            || (setting.Place == GpuSettingPlace.NvidiaTool && data == 1);
        return read.All(r => MakersOwn(r.Data)) ? GpuOptionState.Off : GpuOptionState.Other;
    }
}
