using System.ComponentModel;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Windows;

namespace Dydus.Engine;

/// <summary>What came of NVIDIA's setup.</summary>
/// <param name="Card">The entry of the card it was started for.</param>
/// <param name="Others">The entries of the other NVIDIA cards whose driver it changed, or may still change.</param>
/// <param name="TimedOut">It still runs.</param>
internal sealed record NvidiaRun(HistoryEntry Card, IReadOnlyList<HistoryEntry> Others, bool TimedOut = false);

/// <summary>
/// NVIDIA's setup for one card and what it does to the others. WHY all of them: the setup puts the driver on every NVIDIA card
/// in the PC it has one for, and there is no switch to leave one out. So each of them is backed up first, and each one whose
/// driver changed gets a history entry, which is its way back.
/// </summary>
internal static class NvidiaInstall
{
    /// <summary>
    /// Why the setup must not run although it is an update for the card, or null: another NVIDIA card has a newer driver, or one
    /// from the PC's maker, and would get this one too. The check says so already (<see cref="GpuChecker.WithOtherCards"/>); this is
    /// for a driver that changed since.
    /// </summary>
    /// <param name="alsoFor">The other cards the package is for (<see cref="GpuCheck.PackageAlsoFor"/>).</param>
    public static string? OtherCardProblem(GpuDriverOffer offer, IReadOnlyList<string> alsoFor, IReadOnlyList<Device> scan) =>
        scan.FirstOrDefault(d => alsoFor.Contains(d.InstanceId, StringComparer.OrdinalIgnoreCase) && !GpuUpdateRule.MayGetWithAnother(offer, d, null)) is { } other
            ? $"NVIDIA's setup would also replace the driver of {other.DisplayName}, which is newer or comes from the PC's maker"
            : null;

    /// <param name="card">The card as it is now.</param>
    /// <param name="setup">Runs the checked installer.</param>
    public static async Task<NvidiaRun> RunAsync(
        Device card,
        GpuDriverOffer offer,
        HistoryFile history,
        RestorePointHandle? point,
        Func<Task<InstallerRun>> setup,
        CardCalls calls,
        IProgress<UpdateEvent>? progress)
    {
        // WHY before the backup: copying the old driver takes seconds too, and from here on this card is what the run works on.
        progress?.Report(new GpuInstallStarted(card, offer.Version));
        List<Device> cards = [card];
        var ids = new List<string>();
        IReadOnlyList<string?> backups = [];
        HistoryEntry EntryOf(int i, InstallResult result, string? message, Device? after = null) =>
            GpuUpdater.Entry(history, cards[i], offer, result, message, point, backups.ElementAtOrDefault(i), ids.ElementAtOrDefault(i), after) with { Signer = GpuUpdater.InstallerSigner(GpuVendor.Nvidia).CommonName };
        NvidiaRun All(InstallResult result, string? message, IReadOnlyList<Device>? now = null, bool timedOut = false) => new(
            EntryOf(0, result, message, After(now, card)),
            [.. Enumerable.Range(1, cards.Count - 1).Select(i => EntryOf(i, result, message, After(now, cards[i])))],
            timedOut);

        try
        {
            cards.AddRange(GpuDevices.Find(calls.Scan()).Where(g => g.Vendor == GpuVendor.Nvidia && !Same(g.Device, card)).Select(g => g.Device));
            foreach (var _ in cards)
            {
                ids.Add(history.Current.NewId(DateTimeOffset.Now, ids));
            }

            backups = calls.BackUp(cards, ids);

            // WHY "restart needed" in the note: that entry names no version, and Windows' number of the new driver is not known
            // before it is in.
            history.BeginInstall([.. cards.Select((_, i) => EntryOf(i, InstallResult.RebootRequired, null))]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            calls.DeleteUnused(backups, []);
            backups = [];
            return new NvidiaRun(EntryOf(0, InstallResult.Failed, $"backup failed, not installed: {ex.Message}"), []);
        }

        InstallerRun ran;
        try
        {
            ran = await setup().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // WHY every exception, with the backups in the entries: the installer may have started (or been blocked by security
            // software); either way the run must end in history entries that keep the way back.
            return All(InstallResult.Failed, $"the installer could not be run: {ex.Message}");
        }

        IReadOnlyList<Device> now;
        try
        {
            now = calls.ScanAfter(cards);
        }
        catch (Win32Exception ex)
        {
            return All(InstallResult.Failed, $"the graphics card could not be checked after the install: {ex.Message}", timedOut: ran.TimedOut);
        }

        if (ran.TimedOut)
        {
            return All(InstallResult.Failed, GpuUpdater.TimedOutReason, now, timedOut: true);
        }

        var report = GpuInstaller.Interpret(GpuVendor.Nvidia, ran.ExitCode!.Value);
        HistoryEntry Decided(int i, bool waits)
        {
            var after = After(now, cards[i]);

            // WHY no old version when it is another one now: any change needs its way back, also one to a lower number.
            // WHY Windows' own driver counts as none: the card falls back to it when the setup fails after it removed the old one.
            var before = VersionOf(cards[i]);
            var has = after is null || GpuUpdateRule.HasNoVendorDriver(after) ? null : VersionOf(after);
            var decided = GpuInstaller.Decide(report, has == before ? before : null, has, waits);
            var result = decided.Status switch
            {
                GpuInstallStatus.Installed => InstallResult.Installed,
                GpuInstallStatus.RebootRequired => InstallResult.RebootRequired,
                _ => InstallResult.Failed,
            };
            string? message = decided.Message;
            if (result == InstallResult.RebootRequired)
            {
                message ??= Updater.RestartReason;
            }
            else if (result == InstallResult.Installed && GpuUpdater.ProblemAfterInstall(cards[i], after) is { } problem)
            {
                message = message is null ? problem : $"{message}; {problem}";
            }

            return EntryOf(i, result, message, after);
        }

        var entry = Decided(0, NeedsRestart(After(now, card)));

        // WHY: the restart the setup asked for may be what the others wait for too, unless the card it was for has the new driver
        // already; then one that still has the old driver was left alone.
        bool allWait = entry.Result == InstallResult.RebootRequired && VersionOf(After(now, card)) == VersionOf(card);
        var others = new List<HistoryEntry>();
        for (int i = 1; i < cards.Count; i++)
        {
            var after = After(now, cards[i]);
            bool waits = allWait || NeedsRestart(after);
            if (waits || VersionOf(after) != VersionOf(cards[i]))
            {
                others.Add(Decided(i, waits));
            }
            else
            {
                history.LeftAlone(ids[i]);
            }
        }

        calls.DeleteUnused(backups, [entry.BackupFolder, .. others.Select(o => o.BackupFolder)]);
        return new NvidiaRun(entry, others);
    }

    private static Device? After(IReadOnlyList<Device>? now, Device before) => now?.FirstOrDefault(d => Same(d, before));

    private static DriverVersion? VersionOf(Device? device) => DriverVersion.ParseOrNull(device?.Driver?.Version);

    /// <summary>WHY also one that is gone: what it has is only known when it is back, and until then its way back must stay.</summary>
    private static bool NeedsRestart(Device? device) => device is null || DeviceRestart.Needed(device);

    private static bool Same(Device a, Device b) => string.Equals(a.InstanceId, b.InstanceId, StringComparison.OrdinalIgnoreCase);
}
