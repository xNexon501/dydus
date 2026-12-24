using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.Inf;
using Dydus.Core.Offline;
using Dydus.Sources.Download;
using Dydus.Sources.Gpu;
using Dydus.Windows.Trust;

namespace Dydus.Engine;

/// <summary>
/// NVIDIA's and AMD's installers in the offline folder: downloaded and checked on the PC with internet, copied back out on the one
/// without. Intel's driver is a package of the Microsoft Update Catalog and goes the way of the other drivers.
/// <para>
/// NVIDIA's installer is the only thing that is ever run from what was in the folder. It is a copy in the admin-only work folder
/// with the size and SHA-256 of the manifest, NVIDIA's signature and the promised release (<see cref="NvidiaPackage"/>); what the
/// PC without internet can't ask is whether NVIDIA's certificate was revoked, and the PC that downloaded the file did.
/// </para>
/// </summary>
internal static class OfflineCards
{
    /// <summary>The cards that get the same installer, with their rows.</summary>
    internal sealed record Wanted(GpuDriverOffer Offer, IReadOnlyList<(int Index, GpuDevice Card)> Cards);

    /// <summary>One entry per installer. WHY: NVIDIA has one file for many cards, and it is about 1 GB.</summary>
    internal static List<Wanted> ByInstaller(IEnumerable<(int Index, GpuCheck Check)> cards) =>
        [.. cards.GroupBy(c => c.Check.Offer!.DownloadUrl!).Select(g => new Wanted(g.First().Check.Offer!, [.. g.Select(c => (c.Index, c.Check.Gpu))]))];

    /// <summary>The same installer, whatever card it was downloaded for.</summary>
    internal static bool IsSame(OfflineCard saved, GpuDriverOffer offer) =>
        saved.Vendor == offer.Vendor && saved.Version == offer.Version && saved.InternalBuild == offer.InternalBuild && saved.DownloadUrl == offer.DownloadUrl?.AbsoluteUri;

    /// <summary>The folder's entry for these cards too; null when it names them all already.</summary>
    internal static OfflineCard? WithCards(OfflineCard saved, IEnumerable<GpuDevice> cards)
    {
        var missing = cards.Where(c => !saved.IsFor(c)).Select(OfflineCard.IdOf).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return missing.Count == 0 ? null : saved with { CardIds = [.. saved.CardIds, .. missing] };
    }

    /// <summary>Downloads one installer into <paramref name="directory"/>.</summary>
    /// <param name="folder">The offline folder.</param>
    /// <exception cref="IOException">The folder's drive has no room for it.</exception>
    internal static async Task<string> DownloadAsync(string folder, Wanted wanted, int count, string directory, IProgress<UpdateEvent>? progress, CancellationToken ct)
    {
        var (index, card) = wanted.Cards[0];
        foreach (var (other, _) in wanted.Cards.Skip(1))
        {
            progress?.Report(new DownloadJoined(other));
        }

        // WHY before the download: it is about 1 GB, and a stick is often small.
        PackageFolder.RequireFreeSpace(folder, wanted.Offer.SizeBytes ?? 0);
        progress?.Report(new DownloadStarted(index, count, card.Device));
        using var downloader = GpuInstallerDownload.CreateDownloader(wanted.Offer.Vendor, installsHere: false);
        var download = GpuInstallerDownload.For(wanted.Offer);
        var bytes = progress is null ? null : new Updater.InlineProgress<DownloadProgress>(p => progress.Report(new DownloadProgressed(index, p)));
        string installer = await downloader.DownloadAsync(download, directory, ct, bytes).ConfigureAwait(false);
        progress?.Report(new DownloadFinished(index, download, new FileInfo(installer).Length));
        return installer;
    }

    /// <summary>
    /// Why a downloaded installer is not the maker's own for these cards, or null. WHY the release here too, although NVIDIA's lookup
    /// named the file: the PC without internet refuses a package that does not pass, and there nobody can download another one.
    /// </summary>
    /// <param name="installer">Held open so it can't change.</param>
    /// <param name="work">An admin-only folder.</param>
    internal static string? Problem(FileStream installer, Wanted wanted, TargetPlatform platform, string work, CancellationToken ct)
    {
        if (GpuUpdater.InstallerProblem(installer.Name, wanted.Offer) is { } problem)
        {
            return problem;
        }

        if (wanted.Offer.Vendor != GpuVendor.Nvidia)
        {
            return null;
        }

        var infs = GpuUpdater.NvidiaInfs(installer, work, ct);
        return wanted.Cards.Select(c => NvidiaPackage.Mismatch(c.Card.Device, infs, platform, wanted.Offer.Version)).FirstOrDefault(p => p is not null);
    }

    /// <summary>What to call the card in the installer's folder name. WHY not always its own name: without its maker's driver Windows calls it a "Basic Display Adapter".</summary>
    internal static string NameOf(GpuDevice card) =>
        GpuUpdateRule.HasNoVendorDriver(card.Device) ? card.Vendor.ToString().ToUpperInvariant() : card.Device.DisplayName;

    /// <summary>The manifest's installers with their offers, in its order.</summary>
    /// <exception cref="InvalidDataException">An entry names an address its maker doesn't have.</exception>
    internal static List<(GpuDriverOffer Offer, OfflineCard Card)> Offers(OfflineManifest manifest) => [.. manifest.Cards.Select(card =>
    {
        var offer = card.ToOffer();
        try
        {
            // WHY although nothing is downloaded: the question before the install names the address as the source.
            _ = GpuInstallerDownload.For(offer);
        }
        catch (Dydus.Sources.SourceException ex)
        {
            throw new InvalidDataException(ex.Message, ex);
        }

        return (offer, card);
    })];

    /// <summary>Copies an installer from the folder into a new folder in <paramref name="work"/>, with its size and SHA-256 checked.</summary>
    /// <param name="work">The run's admin-only folder for the card.</param>
    /// <returns>The path of the copy.</returns>
    /// <exception cref="PackageVerificationException">The file is not the one the manifest lists.</exception>
    /// <exception cref="IOException">It can't be read, or there is no room for it.</exception>
    /// <param name="copied">See <see cref="PackageFolder.Read"/>.</param>
    internal static string CopyToWork(string folder, OfflineCard card, string work, CancellationToken ct, Action<long, long>? copied = null)
    {
        PackageFolder.RequireFreeSpace(work, card.Files[0].Bytes + GpuInstallerDownload.ReserveBytes);
        string copy = Path.Combine(work, "copy");
        PackageFolder.Read(folder, card.Folder, card.Files, copy, OfflineDrivers.NotTheDownloadedFile, ct, copied);
        return PackageFolder.PathIn(copy, card.Files[0].Path);
    }
}
